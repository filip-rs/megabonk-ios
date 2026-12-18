using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace Bonk.Assets.Shaders;

/// <summary>
/// Turns the shader blobs of a desktop Linux player (OpenGLCore + Vulkan) into iOS Metal shader blobs.
/// The Vulkan programs already hold compiled SPIR-V; SMOL-V sections are decoded, cross-compiled to MSL with
/// SPIRV-Cross, and written back in Unity's 2023.2 Metal program/parameter formats together with the per-stage
/// serialized player subprogram tables.
/// </summary>
public sealed class ShaderConverter
{
    private readonly UnityShaderCompiler _compiler;
    private readonly Action<string> _log;

    public ShaderConverter(UnityShaderCompiler compiler, Action<string>? log = null)
    {
        _compiler = compiler;
        _log = log ?? (_ => { });
    }

    private sealed record StageOutput(uint Model, uint GpuProgramType, ProgramEntry Program, ShaderParameterBlob Params);

    private sealed record StageItem(AssetTypeValueField Template, uint ProgramBlob, uint ParamBlob, int GpuProgramType, int Requirements);

    private sealed class CommonParams
    {
        public List<ParamEntry> Textures = [];
        public List<(ParamEntry Binding, ParamConstantBuffer Buffer)> ConstantBuffers = [];
        public List<ParamEntry> StructuredBuffers = [];
        public string ExtraName = "";
        public List<byte[]> ExtraRecords = [];
        public Dictionary<(uint Set, uint Bind), (ParamEntry Entry, ParamConstantBuffer Buffer)> GlslBuffers = [];
    }

    private static (uint Set, uint Bind) DecodeSlot(uint slot) => ((slot >> 16) & 0xFF, slot & 0xFFFF);

    private static string MetalCbName(string name, uint model)
    {
        if (name == "$Globals" || name.StartsWith("PGlobals", StringComparison.Ordinal) || name.StartsWith("VGlobals", StringComparison.Ordinal))
            return model == 0 ? "VGlobals" : "FGlobals";
        return name;
    }

    private static (uint Set, uint Bind) DecodeCommonSlot(int index, bool buffer)
    {
        uint s = unchecked((uint)index);
        if ((s & 0xFFFF0000u) != 0) return ((s >> 16) & 0xFF, s & 0xFFFF);
        return (buffer ? 1u : 0u, s);
    }

    public int Convert(AssetsManager manager, AssetsFileInstance file)
    {
        int count = 0;
        foreach (var info in file.file.AssetInfos)
        {
            if (info.TypeId != 48) continue;
            var bf = ReadField(manager, file, info);
            if (bf is null) continue;
            if (ConvertShader(bf, $"{file.name} #{info.PathId}")) count++;
            if (count > 0) info.SetNewData(bf);
        }
        return count;
    }

    public static AssetTypeValueField? ReadField(AssetsManager manager, AssetsFileInstance file, AssetFileInfo info, TypeTreeDatabase? db = null)
    {
        var meta = file.file.Metadata;
        if (meta.TypeTreeEnabled) return manager.GetBaseField(file, info);
        if (db is null) return null;
        var type = db.Find(info.TypeId, meta.FindTypeTreeTypeByID(info.TypeId)?.TypeHash ?? new Hash128());
        return type is null ? null : TypeTreeDatabase.Read(file, info, type);
    }

    /// <summary>Converts one Shader object field tree in place. Returns false if it has no Vulkan blob to convert.</summary>
    public bool ConvertShader(AssetTypeValueField shader, string label)
    {
        var platformsField = shader["platforms"]["Array"];
        var platforms = platformsField.Children.Select(c => c.AsUInt).ToList();
        if (platforms.Count == 1 && platforms[0] == 14) return false; // already Metal
        if (!platforms.Contains(18u) && !platforms.Contains(15u))
        {
            _log($"shader {label}: no Vulkan/GLSL blob (platforms [{string.Join(",", platforms)}]), left unchanged");
            return false;
        }

        var blobs = ShaderBlob.ReadAll(shader);
        var form = shader["m_ParsedForm"];
        bool anyVk = false;
        if (platforms.Contains(18u))
        {
            foreach (var sub in form["m_SubShaders"]["Array"].Children)
            {
                foreach (var pass in sub["m_Passes"]["Array"].Children)
                {
                    if (pass.IsDummy) continue;
                    var vprog = pass["progVertex"];
                    if (!vprog.IsDummy && ReadVulkanSubPrograms(vprog).Count > 0) { anyVk = true; break; }
                }
                if (anyVk) break;
            }
        }
        if (!anyVk)
        {
            if (!platforms.Contains(15u) || !blobs.TryGetValue(15u, out var glslBlob))
            {
                _log($"shader {label}: no Vulkan programs and no GLSL blob (platforms [{string.Join(",", platforms)}]), left unchanged");
                return false;
            }
            return ConvertGlslShader(shader, glslBlob, label);
        }
        if (!blobs.TryGetValue(18u, out var vkBlob))
        {
            _log($"shader {label}: no blob for platform 18, left unchanged");
            return false;
        }
        var newBlob = new ShaderBlob();
        var entryMap = new Dictionary<string, uint>();
        uint AddEntry(byte[] bytes)
        {
            var key = System.Convert.ToHexString(SHA256.HashData(bytes));
            if (entryMap.TryGetValue(key, out var idx)) return idx;
            idx = (uint)newBlob.Entries.Count;
            newBlob.Entries.Add(bytes);
            entryMap[key] = idx;
            return idx;
        }

        int convertedPasses = 0;
        bool sawFragment = false;
        bool sawVertex = false;

        foreach (var sub in form["m_SubShaders"]["Array"].Children)
        {
            foreach (var pass in sub["m_Passes"]["Array"].Children)
            {
                if (pass.IsDummy) continue;
                var vprog = pass["progVertex"];
                if (vprog.IsDummy) continue;
                var sources = ReadVulkanSubPrograms(vprog);
                if (sources.Count == 0)
                {
                    ClearPlayerPrograms(vprog);
                    if (!pass["progFragment"].IsDummy) ClearPlayerPrograms(pass["progFragment"]);
                    continue;
                }
                var common = ReadCommonParams(pass);

                // Templates from the populated (desktop) vertex program field tree.
                var pspTemplateField = ValueBuilder.Clone(vprog["m_PlayerSubPrograms"]);
                var pbiTemplateField = ValueBuilder.Clone(vprog["m_ParameterBlobIndices"]);
                var itemTemplate = pspTemplateField["Array"].Children
                    .SelectMany(t => t["Array"].Children).FirstOrDefault()
                    ?? throw new InvalidDataException($"shader {label}: no subprogram item template");
                var pbiItemTemplate = pbiTemplateField["Array"].Children
                    .SelectMany(t => t["Array"].Children).FirstOrDefault()
                    ?? throw new InvalidDataException($"shader {label}: no parameter-blob index template");

                var stageItems = new Dictionary<int, List<StageItem>>
                {
                    [0] = [], [4] = []
                };
                var compiledCache = new Dictionary<(uint blob, uint param), List<StageOutput>>();

                foreach (var src in sources)
                {
                    if (!compiledCache.TryGetValue((src.BlobIndex, src.ParamIndex), out var outputs))
                    {
                        outputs = CompileVariant(vkBlob, src.BlobIndex, src.ParamIndex, label, common);
                        compiledCache[(src.BlobIndex, src.ParamIndex)] = outputs;
                    }
                    foreach (var o in outputs)
                    {
                        if (o.Model is not (0u or 4u))
                        {
                            _log($"shader {label}: skipping unsupported SPIR-V stage model {o.Model}");
                            continue;
                        }
                        if (!stageItems.TryGetValue((int)o.Model, out var list))
                        {
                            list = []; stageItems[(int)o.Model] = list;
                        }
                        uint progIdx = AddEntry(o.Program.Write());
                        uint paramIdx = AddEntry(o.Params.Write());
                        var item = ValueBuilder.Clone(src.Template);
                        item["m_BlobIndex"].AsUInt = progIdx;
                        item["m_GpuProgramType"].AsInt = (int)o.GpuProgramType;
                        list.Add(new StageItem(item, progIdx, paramIdx, (int)o.GpuProgramType, src.Requirements));
                        if (o.Model == 0) sawVertex = true; else if (o.Model == 4) sawFragment = true;
                    }
                }

                if (stageItems[0].Count > 0) SetStageProgram(pass["progVertex"], stageItems[0], pspTemplateField, pbiTemplateField, pbiItemTemplate);
                if (stageItems[4].Count > 0) SetStageProgram(pass["progFragment"], stageItems[4], pspTemplateField, pbiTemplateField, pbiItemTemplate);
                convertedPasses++;
            }
        }

        if (convertedPasses == 0)
        {
            _log($"shader {label}: no convertible passes");
            return false;
        }
        uint stageCount = sawFragment && sawVertex ? 2u : 1u;
        ShaderBlob.WriteAll(shader, [(14u, newBlob)], [stageCount]);
        return true;
    }

    private sealed record SubSource(AssetTypeValueField Template, uint BlobIndex, uint ParamIndex, int Requirements);

    private static List<SubSource> ReadVulkanSubPrograms(AssetTypeValueField vprog)
    {
        var result = new List<SubSource>();
        var pspTiers = vprog["m_PlayerSubPrograms"]["Array"].Children;
        var pbiField = vprog["m_ParameterBlobIndices"];
        var pbiTiers = pbiField.IsDummy ? [] : pbiField["Array"].Children;
        for (int tier = 0; tier < pspTiers.Count; tier++)
        {
            var items = pspTiers[tier]["Array"].Children;
            if (items.Count == 0) continue;
            var pbis = tier < pbiTiers.Count ? pbiTiers[tier]["Array"].Children : [];
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                int gpu = it["m_GpuProgramType"].AsInt;
                if (gpu != 25) continue; // Vulkan
                uint blob = it["m_BlobIndex"].AsUInt;
                uint param = i < pbis.Count ? pbis[i].AsUInt : blob;
                int req = (int)it["m_ShaderRequirements"].AsLong;
                result.Add(new SubSource(ValueBuilder.Clone(it), blob, param, req));
            }
        }
        return result;
    }

    private List<StageOutput> CompileVariant(ShaderBlob vkBlob, uint programIndex, uint paramIndex, string label, CommonParams common)
    {
        if (programIndex >= vkBlob.Entries.Count) throw new InvalidDataException($"shader {label}: blob index {programIndex} out of range");
        if (paramIndex >= vkBlob.Entries.Count) throw new InvalidDataException($"shader {label}: parameter blob index {paramIndex} out of range");
        var program = ProgramEntry.Parse(vkBlob.Entries[(int)programIndex]);
        var linuxParams = ShaderParameterBlob.Parse(vkBlob.Entries[(int)paramIndex]);
        var sections = ProgramEntry.ReadVulkanSmolvSections(program.Code);
        var outputs = new List<StageOutput>();
        foreach (var compressed in sections)
        {
            var spirv = _compiler.DecodeSmolv(compressed);
            var module = SpirvModule.Parse(spirv);
            if (module.ExecutionModel is not (0u or 4u))
            {
                outputs.Add(new StageOutput(module.ExecutionModel, 0, program, linuxParams));
                continue;
            }
            outputs.Add(BuildStage(spirv, module, program, linuxParams, common, label, flipVertexY: true));
        }
        return outputs;
    }

    private sealed record GlslPrepared(string Vertex, string Fragment, List<(uint Source, uint Target)> Channels);

    private bool ConvertGlslShader(AssetTypeValueField shader, ShaderBlob glslBlob, string label)
    {
        var form = shader["m_ParsedForm"];
        var newBlob = new ShaderBlob();
        var entryMap = new Dictionary<string, uint>();
        uint AddEntry(byte[] bytes)
        {
            var key = System.Convert.ToHexString(SHA256.HashData(bytes));
            if (entryMap.TryGetValue(key, out var idx)) return idx;
            idx = (uint)newBlob.Entries.Count;
            newBlob.Entries.Add(bytes);
            entryMap[key] = idx;
            return idx;
        }

        int convertedPasses = 0;
        bool sawVertex = false, sawFragment = false;
        foreach (var sub in form["m_SubShaders"]["Array"].Children)
        {
            foreach (var pass in sub["m_Passes"]["Array"].Children)
            {
                if (pass.IsDummy) continue;
                var vprog = pass["progVertex"];
                if (vprog.IsDummy) continue;
                var sources = ReadGlslSubPrograms(vprog);
                if (sources.Count == 0)
                {
                    ClearPlayerPrograms(vprog);
                    if (!pass["progFragment"].IsDummy) ClearPlayerPrograms(pass["progFragment"]);
                    continue;
                }
                var common = ReadCommonParams(pass);
                var pspTemplateField = ValueBuilder.Clone(vprog["m_PlayerSubPrograms"]);
                var pbiTemplateField = ValueBuilder.Clone(vprog["m_ParameterBlobIndices"]);
                var pbiItemTemplate = pbiTemplateField["Array"].Children
                    .SelectMany(t => t["Array"].Children).FirstOrDefault()
                    ?? throw new InvalidDataException($"shader {label}: no parameter-blob index template");
                var stageItems = new Dictionary<int, List<StageItem>> { [0] = [], [4] = [] };
                var cache = new Dictionary<(uint Blob, uint Param), List<StageOutput>>();
                foreach (var src in sources)
                {
                    if (!cache.TryGetValue((src.BlobIndex, src.ParamIndex), out var outputs))
                    {
                        if (src.BlobIndex >= glslBlob.Entries.Count) throw new InvalidDataException($"shader {label}: GLSL blob index {src.BlobIndex} out of range");
                        if (src.ParamIndex >= glslBlob.Entries.Count) throw new InvalidDataException($"shader {label}: GLSL parameter blob index {src.ParamIndex} out of range");
                        var glslProg = ProgramEntry.Parse(glslBlob.Entries[(int)src.BlobIndex]);
                        var linuxParams = ShaderParameterBlob.Parse(glslBlob.Entries[(int)src.ParamIndex]);
                        var glsl = Encoding.UTF8.GetString(glslProg.Code).TrimEnd('\0');
                        var prepared = PrepareGlslStages(glsl);
                        outputs = [];
                        foreach (var (stage, model) in new[] { ("vert", 0u), ("frag", 4u) })
                        {
                            var sourceText = model == 0 ? prepared.Vertex : prepared.Fragment;
                            if (string.IsNullOrWhiteSpace(sourceText)) continue;
                            var spv = CompileGlslWithGlslang(sourceText, stage, label);
                            var module = SpirvModule.Parse(spv);
                            if (module.ExecutionModel != model) throw new InvalidDataException($"shader {label}: glslang produced model {module.ExecutionModel} for {stage}");
                            var blocks = ExtractGlslUniformBlocks(spv, label);
                            outputs.Add(BuildStage(spv, module, glslProg, linuxParams, common, $"{label}/{stage}", flipVertexY: false,
                                glslBuffers: blocks, vertexChannels: model == 0 ? prepared.Channels : null));
                        }
                        cache[(src.BlobIndex, src.ParamIndex)] = outputs;
                    }
                    foreach (var o in outputs)
                    {
                        uint progIdx = AddEntry(o.Program.Write());
                        uint paramIdx = AddEntry(o.Params.Write());
                        var item = ValueBuilder.Clone(src.Template);
                        item["m_BlobIndex"].AsUInt = progIdx;
                        item["m_GpuProgramType"].AsInt = (int)o.GpuProgramType;
                        stageItems[(int)o.Model].Add(new StageItem(item, progIdx, paramIdx, (int)o.GpuProgramType, src.Requirements));
                        if (o.Model == 0) sawVertex = true; else if (o.Model == 4) sawFragment = true;
                    }
                }
                if (stageItems[0].Count > 0) SetStageProgram(pass["progVertex"], stageItems[0], pspTemplateField, pbiTemplateField, pbiItemTemplate);
                if (stageItems[4].Count > 0)
                {
                    if (pass["progFragment"].IsDummy) throw new InvalidDataException($"shader {label}: GLSL pass has fragment stage but progFragment is missing");
                    SetStageProgram(pass["progFragment"], stageItems[4], pspTemplateField, pbiTemplateField, pbiItemTemplate);
                }
                convertedPasses++;
            }
        }
        if (convertedPasses == 0)
        {
            _log($"shader {label}: no convertible GLSL passes");
            return false;
        }
        ShaderBlob.WriteAll(shader, [(14u, newBlob)], [sawVertex && sawFragment ? 2u : 1u]);
        return true;
    }

    private static List<SubSource> ReadGlslSubPrograms(AssetTypeValueField vprog)
    {
        var result = new List<SubSource>();
        var pspTiers = vprog["m_PlayerSubPrograms"]["Array"].Children;
        var pbiField = vprog["m_ParameterBlobIndices"];
        var pbiTiers = pbiField.IsDummy ? [] : pbiField["Array"].Children;
        for (int tier = 0; tier < pspTiers.Count; tier++)
        {
            var items = pspTiers[tier]["Array"].Children;
            if (items.Count == 0) continue;
            var pbis = tier < pbiTiers.Count ? pbiTiers[tier]["Array"].Children : [];
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                int gpu = it["m_GpuProgramType"].AsInt;
                if (gpu is not (6 or 7 or 8)) continue; // OpenGL Core GLSL
                uint blob = it["m_BlobIndex"].AsUInt;
                uint param = i < pbis.Count ? pbis[i].AsUInt : blob;
                int req = (int)it["m_ShaderRequirements"].AsLong;
                result.Add(new SubSource(ValueBuilder.Clone(it), blob, param, req));
            }
        }
        return result;
    }

    private static (string Vertex, string Fragment) SplitGlslStages(string glsl)
    {
        var lines = glsl.Replace("\r\n", "\n").Split('\n');
        var vert = new StringBuilder();
        var frag = new StringBuilder();
        StringBuilder? cur = null;
        int depth = 0;
        foreach (var line in lines)
        {
            var t = line.Trim();
            if (cur is null)
            {
                if (t == "#ifdef VERTEX") { cur = vert; depth = 1; continue; }
                if (t == "#ifdef FRAGMENT") { cur = frag; depth = 1; continue; }
                continue;
            }
            if (t.StartsWith("#if", StringComparison.Ordinal)) depth++;
            else if (t == "#endif")
            {
                depth--;
                if (depth == 0) { cur = null; continue; }
            }
            cur.Append(line).Append('\n');
        }
        if (vert.Length == 0 && frag.Length == 0)
            throw new InvalidDataException("GLSL program has no VERTEX/FRAGMENT sections");
        return (vert.ToString(), frag.ToString());
    }

    private static readonly Regex GlslDeclRe = new(@"^(\s*)(?:layout\s*\(([^)]*)\)\s*)?(in|out)\s+(.+?)\s+([A-Za-z_][A-Za-z0-9_]*)(\s*\[[^\]]*\])?\s*;\s*$", RegexOptions.Compiled);

    private static uint MeshChannelOf(string name)
    {
        var n = name.StartsWith("in_", StringComparison.Ordinal) ? name[3..] : name;
        if (n.StartsWith("POSITION", StringComparison.Ordinal)) return 0;
        if (n.StartsWith("NORMAL", StringComparison.Ordinal)) return 1;
        if (n.StartsWith("TANGENT", StringComparison.Ordinal)) return 2;
        if (n.StartsWith("COLOR", StringComparison.Ordinal)) return 3;
        if (n.StartsWith("TEXCOORD", StringComparison.Ordinal))
        {
            int idx = 0;
            int p = 8;
            while (p < n.Length && char.IsDigit(n[p])) { idx = idx * 10 + (n[p] - '0'); p++; }
            return (uint)(4 + idx);
        }
        if (n.StartsWith("BLENDWEIGHT", StringComparison.Ordinal)) return 12;
        if (n.StartsWith("BLENDINDICES", StringComparison.Ordinal)) return 13;
        return 0;
    }

    private static GlslPrepared PrepareGlslStages(string glsl)
    {
        var (vertRaw, fragRaw) = SplitGlslStages(glsl);
        var vLines = vertRaw.Replace("\r\n", "\n").Split('\n').ToList();
        var fLines = fragRaw.Replace("\r\n", "\n").Split('\n').ToList();

        var vInputLocs = new Dictionary<string, uint>();
        var vInputList = new List<(string Name, uint Loc)>();
        uint nextIn = 0;
        foreach (var line in vLines)
        {
            var m = GlslDeclRe.Match(line);
            if (!m.Success || m.Groups[3].Value != "in") continue;
            var name = m.Groups[5].Value;
            vInputLocs[name] = nextIn;
            vInputList.Add((name, nextIn));
            nextIn++;
        }

        var varyingLocs = new Dictionary<string, uint>();
        uint nextVary = 0;
        foreach (var line in vLines)
        {
            var m = GlslDeclRe.Match(line);
            if (!m.Success || m.Groups[3].Value != "out") continue;
            var name = m.Groups[5].Value;
            if (name.StartsWith("gl_", StringComparison.Ordinal)) continue;
            if (!varyingLocs.ContainsKey(name)) varyingLocs[name] = nextVary++;
        }
        var fragInputLocs = new Dictionary<string, uint>();
        foreach (var line in fLines)
        {
            var m = GlslDeclRe.Match(line);
            if (!m.Success || m.Groups[3].Value != "in") continue;
            var name = m.Groups[5].Value;
            if (name.StartsWith("gl_", StringComparison.Ordinal)) continue;
            if (varyingLocs.TryGetValue(name, out var loc)) fragInputLocs[name] = loc;
            else
            {
                loc = nextVary++;
                varyingLocs[name] = loc;
                fragInputLocs[name] = loc;
            }
        }
        var fragOutputLocs = new Dictionary<string, uint>();
        uint nextOut = 0;
        foreach (var line in fLines)
        {
            var m = GlslDeclRe.Match(line);
            if (!m.Success || m.Groups[3].Value != "out") continue;
            var name = m.Groups[5].Value;
            uint loc = nextOut++;
            var existing = m.Groups[2].Value;
            var lm = Regex.Match(existing, @"location\s*=\s*(\d+)");
            if (lm.Success) loc = uint.Parse(lm.Groups[1].Value);
            fragOutputLocs[name] = loc;
            if (loc >= nextOut) nextOut = loc + 1;
        }

        string RewriteStage(List<string> lines, bool vertex)
        {
            var output = new List<string>();
            foreach (var line in lines)
            {
                var t = line.Trim();
                if (t.StartsWith("#version", StringComparison.Ordinal))
                {
                    output.Add(line);
                    if (!lines.Any(l => l.Contains("GL_ARB_shading_language_420pack", StringComparison.Ordinal)))
                    {
                        output.Add("#extension GL_ARB_shading_language_420pack : require");
                        if (!lines.Any(l => l.Contains("GL_ARB_separate_shader_objects", StringComparison.Ordinal)))
                            output.Add("#extension GL_ARB_separate_shader_objects : require");
                    }
                    continue;
                }
                if (t.Contains("#define UNITY_LOCATION(x)", StringComparison.Ordinal))
                {
                    output.Add(line.Replace("layout(location = x)", "layout(set = 0, binding = x)"));
                    continue;
                }
                if (t.Contains("#define UNITY_BINDING(x)", StringComparison.Ordinal) && line.Contains("layout(binding = x, std140)", StringComparison.Ordinal))
                {
                    output.Add(line.Replace("layout(binding = x, std140)", "layout(set = 1, binding = x, std140)"));
                    continue;
                }
                var m = GlslDeclRe.Match(line);
                if (m.Success)
                {
                    var dir = m.Groups[3].Value;
                    var name = m.Groups[5].Value;
                    uint loc;
                    if (vertex && dir == "in") loc = vInputLocs[name];
                    else if (vertex && dir == "out") loc = varyingLocs.TryGetValue(name, out var vl) ? vl : 0;
                    else if (!vertex && dir == "in") loc = fragInputLocs.TryGetValue(name, out var fl) ? fl : 0;
                    else loc = fragOutputLocs.TryGetValue(name, out var ol) ? ol : 0;
                    output.Add($"{m.Groups[1].Value}layout(location = {loc}) {dir} {m.Groups[4].Value} {name}{m.Groups[6].Value};");
                    continue;
                }
                if (line.Contains("sampler", StringComparison.Ordinal) && !t.StartsWith("#define", StringComparison.Ordinal))
                {
                    var transformed = Regex.Replace(line, @"layout\s*\(\s*location\s*=\s*(\d+)\s*\)", "layout(set = 0, binding = $1)");
                    output.Add(transformed);
                    continue;
                }
                output.Add(line);
            }

            // Wrap plain uniforms into a std140 global block.
            var uniforms = new List<string>();
            int insertAt = -1;
            var withBlock = new List<string>();
            for (int i = 0; i < output.Count; i++)
            {
                var line = output[i];
                var t = line.Trim();
                if (t.StartsWith("uniform ", StringComparison.Ordinal) && !t.Contains("sampler", StringComparison.Ordinal) &&
                    !t.Contains("image", StringComparison.Ordinal) && !t.Contains("{", StringComparison.Ordinal))
                {
                    if (insertAt < 0) insertAt = withBlock.Count;
                    uniforms.Add(Regex.Replace(line, @"^\s*uniform\s+", "    "));
                    continue;
                }
                withBlock.Add(line);
            }
            if (uniforms.Count > 0)
            {
                var block = new List<string> { "layout(set = 1, binding = 0, std140) uniform Globals", "{" };
                block.AddRange(uniforms);
                block.Add("};");
                var final = withBlock.Take(insertAt).Concat(block).Concat(withBlock.Skip(insertAt)).ToList();
                withBlock = final;
            }
            return string.Join("\n", withBlock);
        }

        var vertexOut = RewriteStage(vLines, true);
        var fragOut = RewriteStage(fLines, false);
        var channels = vInputList.Select(x => (Source: MeshChannelOf(x.Name), Target: 13u + x.Loc)).ToList();
        return new GlslPrepared(vertexOut, fragOut, channels);
    }

    private static string? _glslangPath;

    private static string FindGlslang()
    {
        if (_glslangPath is not null) return _glslangPath;
        var candidates = new List<string> { "/usr/bin/glslangValidator", "/usr/local/bin/glslangValidator" };
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(':', StringSplitOptions.RemoveEmptyEntries)) candidates.Add(Path.Combine(dir, "glslangValidator"));
        foreach (var c in candidates) if (File.Exists(c)) return _glslangPath = c;
        throw new FileNotFoundException("glslangValidator not found (needed to convert OpenGL-only shaders to Metal)");
    }

    private static byte[] CompileGlslWithGlslang(string source, string stage, string label)
    {
        var dir = Path.Combine(Path.GetTempPath(), "bonk-glsl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var src = Path.Combine(dir, "shader." + stage);
        var outp = Path.Combine(dir, "shader.spv");
        try
        {
            File.WriteAllText(src, source);
            var psi = new ProcessStartInfo(FindGlslang())
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-V");
            psi.ArgumentList.Add("--target-env");
            psi.ArgumentList.Add("vulkan1.0");
            psi.ArgumentList.Add("-S");
            psi.ArgumentList.Add(stage);
            psi.ArgumentList.Add("--auto-map-locations");
            psi.ArgumentList.Add(src);
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(outp);
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("cannot start glslangValidator");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            proc.WaitForExit();
            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0 || !File.Exists(outp))
                throw new InvalidDataException($"shader {label}: glslang failed for {stage} (exit {proc.ExitCode}): {stderr.Replace('\n', ' ')}{stdout.Replace('\n', ' ')}");
            return File.ReadAllBytes(outp);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private sealed class SpvType
    {
        public int Kind; // 0 scalar, 1 vector, 2 matrix, 3 array, 4 struct, 5 pointer
        public uint Elem;
        public uint Len;
        public uint Count;
        public uint Width;
        public uint Storage;
        public uint[] Members = [];
    }

    private static string ReadSpvString(uint[] words, int start, int count)
    {
        var bytes = new byte[count * 4];
        for (int i = 0; i < count; i++) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[start + i]);
        int n = Array.IndexOf(bytes, (byte)0);
        if (n < 0) n = bytes.Length;
        return Encoding.UTF8.GetString(bytes, 0, n);
    }

    private static Dictionary<(uint Set, uint Bind), (ParamEntry Entry, ParamConstantBuffer Buffer)> ExtractGlslUniformBlocks(byte[] spv, string label)
    {
        var words = new uint[spv.Length / 4];
        for (int i = 0; i < words.Length; i++) words[i] = BinaryPrimitives.ReadUInt32LittleEndian(spv.AsSpan(i * 4));
        if (words.Length < 5 || words[0] != 0x07230203) throw new InvalidDataException($"shader {label}: glslang output is not SPIR-V");
        var names = new Dictionary<uint, string>();
        var memberNames = new Dictionary<(uint, uint), string>();
        var memberOffsets = new Dictionary<(uint, uint), uint>();
        var decorations = new Dictionary<uint, Dictionary<uint, uint>>();
        var types = new Dictionary<uint, SpvType>();
        var constants = new Dictionary<uint, uint>();
        var vars = new List<(uint Id, uint PtrType, uint Storage)>();

        void AddDeco(uint id, uint deco, uint val)
        {
            if (!decorations.TryGetValue(id, out var d)) decorations[id] = d = new Dictionary<uint, uint>();
            d[deco] = val;
        }

        int p = 5;
        while (p < words.Length)
        {
            uint head = words[p];
            int wc = (int)(head >> 16);
            int op = (int)(head & 0xFFFF);
            if (wc <= 0 || p + wc > words.Length) break;
            int a = p + 1;
            switch (op)
            {
                case 5: // OpName
                    names[words[a]] = ReadSpvString(words, a + 1, wc - 2);
                    break;
                case 6: // OpMemberName
                    memberNames[(words[a], words[a + 1])] = ReadSpvString(words, a + 2, wc - 3);
                    break;
                case 71: // OpDecorate
                    if (wc >= 4) AddDeco(words[a], words[a + 1], words[a + 2]);
                    break;
                case 72: // OpMemberDecorate
                    if (wc >= 5 && words[a + 2] == 35) memberOffsets[(words[a], words[a + 1])] = words[a + 3];
                    break;
                case 21: // OpTypeInt
                    types[words[a]] = new SpvType { Kind = 0, Width = words[a + 1] };
                    break;
                case 22: // OpTypeFloat
                    types[words[a]] = new SpvType { Kind = 0, Width = words[a + 1] };
                    break;
                case 23: // OpTypeVector
                    types[words[a]] = new SpvType { Kind = 1, Elem = words[a + 1], Count = words[a + 2] };
                    break;
                case 24: // OpTypeMatrix
                    types[words[a]] = new SpvType { Kind = 2, Elem = words[a + 1], Count = words[a + 2] };
                    break;
                case 28: // OpTypeArray
                    types[words[a]] = new SpvType { Kind = 3, Elem = words[a + 1], Len = words[a + 2] };
                    break;
                case 30: // OpTypeStruct
                {
                    var members = new uint[wc - 2];
                    for (int i = 0; i < members.Length; i++) members[i] = words[a + 1 + i];
                    types[words[a]] = new SpvType { Kind = 4, Members = members };
                    break;
                }
                case 32: // OpTypePointer
                    types[words[a]] = new SpvType { Kind = 5, Elem = words[a + 2], Storage = words[a + 1] };
                    break;
                case 43: // OpConstant
                    if (wc >= 4) constants[words[a + 1]] = words[a + 2];
                    break;
                case 59: // OpVariable
                    vars.Add((words[a + 1], words[a], words[a + 2]));
                    break;
            }
            p += wc;
        }

        uint ConstVal(uint id) => constants.TryGetValue(id, out var v) ? v : 0;
        (uint Kind, uint Rows, uint Cols, uint Matrix, uint Array, uint Bytes) Describe(uint typeId, uint arraySizeOverride = 0)
        {
            if (!types.TryGetValue(typeId, out var t)) return (0, 1, 1, 0, 0, 4);
            switch (t.Kind)
            {
                case 0: return (0, 1, 1, 0, arraySizeOverride, Math.Max(1, t.Width / 8));
                case 1:
                {
                    var elem = Describe(t.Elem);
                    return (0, 1, t.Count, 0, arraySizeOverride, elem.Bytes * t.Count);
                }
                case 2:
                {
                    var col = Describe(t.Elem);
                    return (0, col.Cols, t.Count, 1, arraySizeOverride, col.Bytes * t.Count);
                }
                case 3:
                {
                    uint len = ConstVal(t.Len);
                    var elem = Describe(t.Elem);
                    if (t.Elem != 0 && types.TryGetValue(t.Elem, out var et) && et.Kind == 1 && et.Count == 4)
                    {
                        // array of vec4; handled as matrix by caller when appropriate
                    }
                    return (0, elem.Rows, elem.Cols, 0, arraySizeOverride == 0 ? len : arraySizeOverride, elem.Bytes * len);
                }
                default:
                    return (0, 1, 1, 0, 0, 4);
            }
        }

        var result = new Dictionary<(uint Set, uint Bind), (ParamEntry Entry, ParamConstantBuffer Buffer)>();
        foreach (var v in vars)
        {
            if (v.Storage != 2) continue; // Uniform
            if (!types.TryGetValue(v.PtrType, out var ptr) || !types.TryGetValue(ptr.Elem, out var st) || st.Kind != 4) continue;
            var decos = decorations.TryGetValue(v.Id, out var d) ? d : new Dictionary<uint, uint>();
            uint set = decos.TryGetValue(34, out var s) ? s : 0;
            uint bind = decos.TryGetValue(33, out var b) ? b : 0;
            string blockName = names.TryGetValue(ptr.Elem, out var bn) ? bn : "Globals";
            var cbName = blockName == "Globals" ? "$Globals" : blockName;
            var buf = new ParamConstantBuffer { Name = cbName };
            uint maxEnd = 0;
            for (int i = 0; i < st.Members.Length; i++)
            {
                uint mid = st.Members[i];
                var mname = memberNames.TryGetValue((ptr.Elem, (uint)i), out var mn) ? mn : $"m{i}";
                var off = memberOffsets.TryGetValue((ptr.Elem, (uint)i), out var mo) ? mo : 0;
                if (!types.TryGetValue(mid, out var mt)) continue;
                uint kind = 0, rows = 1, cols = 1, matrix = 0, arr = 0;
                uint bytes = 4;
                if (mt.Kind == 3 && types.TryGetValue(mt.Elem, out var et) && et.Kind == 1 && et.Count == 4 &&
                    (mname.StartsWith("hlslcc_mtx4x4", StringComparison.Ordinal) || mname == "unity_WorldToShadow"))
                {
                    uint len = ConstVal(mt.Len);
                    if (len >= 4 && len % 4 == 0)
                    {
                        rows = 4; cols = 4; matrix = 1; arr = len == 4 ? 0u : len / 4; bytes = len * 16;
                    }
                }
                if (matrix == 0)
                {
                    var desc = Describe(mid);
                    kind = desc.Kind; rows = desc.Rows; cols = desc.Cols; matrix = desc.Matrix; arr = desc.Array; bytes = desc.Bytes;
                    if (mt.Kind == 3)
                    {
                        // plain vector/scalar array
                        var elem = Describe(mt.Elem);
                        kind = 0; rows = 1; cols = elem.Cols; matrix = 0; arr = ConstVal(mt.Len); bytes = elem.Bytes * ConstVal(mt.Len);
                    }
                }
                buf.Fields.Add(new ParamField
                {
                    Name = mname, Kind = kind, Rows = rows, Columns = cols, Matrix = matrix, ArraySize = arr, Offset = off
                });
                if (off + bytes > maxEnd) maxEnd = off + bytes;
            }
            buf.Size = Math.Max(16, (maxEnd + 15) & ~15u);
            var entry = new ParamEntry { Name = cbName, Kind = ParamEntry.KindBufferBinding, Slot = (set << 16) | bind, Extra = 0 };
            result[(set, bind)] = (entry, buf);
        }
        return result;
    }

    private StageOutput BuildStage(byte[] spirv, SpirvModule module, ProgramEntry linuxProgram, ShaderParameterBlob linuxParams, CommonParams common, string label,
        bool flipVertexY = false,
        Dictionary<(uint Set, uint Bind), (ParamEntry Entry, ParamConstantBuffer Buffer)>? glslBuffers = null,
        List<(uint Source, uint Target)>? vertexChannels = null)
    {
        // Parameter blob entries by (descriptor set, binding).
        var cbByBinding = new Dictionary<(uint, uint), ParamEntry>();
        var texByBinding = new Dictionary<(uint, uint), ParamEntry>();
        var samplerByBinding = new Dictionary<(uint, uint), ParamEntry>();
        var structByBinding = new Dictionary<(uint, uint), ParamEntry>();
        static (uint Set, uint Bind) DecodeSlot(uint slot) => ((slot >> 16) & 0xFF, slot & 0xFFFF);
        foreach (var e in linuxParams.Entries)
        {
            if (e.Kind == ParamEntry.KindBufferBinding) cbByBinding[DecodeSlot(e.Slot)] = e;
            else if (e.Kind == ParamEntry.KindTexture) texByBinding[DecodeSlot(e.Slot)] = e;
            else if (e.Kind == ParamEntry.KindSampler) samplerByBinding[DecodeSlot(e.Slot)] = e;
            else if (e.Kind == ParamEntry.KindStructuredBuffer) structByBinding[DecodeSlot(e.Slot)] = e;
        }
        foreach (var e in common.Textures)
        {
            var k = DecodeSlot(e.Slot);
            if (!texByBinding.ContainsKey(k)) texByBinding[k] = e;
        }
        foreach (var (binding, _) in common.ConstantBuffers)
        {
            var k = DecodeSlot(binding.Slot);
            if (!cbByBinding.ContainsKey(k)) cbByBinding[k] = binding;
        }
        foreach (var e in common.StructuredBuffers)
        {
            var k = DecodeSlot(e.Slot);
            if (!structByBinding.ContainsKey(k)) structByBinding[k] = e;
        }

        var bindings = new List<MslBinding>();
        var samplerSlotByVar = new Dictionary<uint, uint>();
        var samplerSlotByBinding = new Dictionary<uint, uint>();
        uint nextBuf = 0, nextTex = 0, nextSamp = 0;
        foreach (var r in module.Resources.Where(r => r.Kind == SpirvResourceKind.Sampler).OrderBy(r => r.Id))
        {
            uint slot = nextSamp++;
            samplerSlotByVar[r.Id] = slot;
            samplerSlotByBinding[r.Binding] = slot;
        }

        var usedBuffers = new List<(string Name, uint Slot)>();
        var overrideBufferNames = new Dictionary<string, ParamConstantBuffer>();
        var seenBuffers = new HashSet<string>();
        var usedStructured = new List<(ParamEntry Entry, uint Slot)>();
        var usedTextures = new List<(ParamEntry Entry, uint Slot, uint Sampler)>();
        var bufferNamesBySlot = new Dictionary<uint, string>();
        var texSlots = new Dictionary<uint, (uint Slot, uint Sampler, ParamEntry Entry)>();

        foreach (var r in module.Resources)
        {
            switch (r.Kind)
            {
                case SpirvResourceKind.UniformBuffer:
                {
                    var key = (r.DescSet, r.Binding);
                    string? glslBufKey = null;
                    ParamEntry? pe = null;
                    if (glslBuffers is not null && glslBuffers.TryGetValue(key, out var gb))
                    {
                        pe = gb.Entry;
                        glslBufKey = gb.Entry.Name;
                    }
                    if (pe is null && !cbByBinding.TryGetValue(key, out pe))
                    {
                        // Some modules don't decorate descriptor set consistently; try binding only.
                        pe = linuxParams.Entries.FirstOrDefault(e => e.Kind == ParamEntry.KindBufferBinding && (e.Slot & 0xFFFF) == r.Binding);
                    }
                    if (pe is null) throw new InvalidDataException($"shader {label}: no Linux constant buffer for set {r.DescSet} binding {r.Binding}");
                    if (!seenBuffers.Add(pe.Name))
                    {
                        uint existing = usedBuffers.First(b => b.Name == pe.Name).Slot;
                        bindings.Add(new MslBinding(module.ExecutionModel, r.DescSet, r.Binding, existing, 0, 0));
                        break;
                    }
                    uint slot = nextBuf++;
                    usedBuffers.Add((pe.Name, slot));
                    if (glslBuffers is not null && glslBuffers.TryGetValue(key, out var gb2)) overrideBufferNames[pe.Name] = gb2.Buffer;
                    bindings.Add(new MslBinding(module.ExecutionModel, r.DescSet, r.Binding, slot, 0, 0));
                    break;
                }
                case SpirvResourceKind.StorageBuffer:
                {
                    var key = (r.DescSet, r.Binding);
                    if (!structByBinding.TryGetValue(key, out var pe))
                        pe = linuxParams.Entries.FirstOrDefault(e => e.Kind == ParamEntry.KindStructuredBuffer && (e.Slot & 0xFFFF) == r.Binding)
                             ?? throw new InvalidDataException($"shader {label}: no Linux structured buffer for set {r.DescSet} binding {r.Binding}");
                    uint slot = nextBuf++;
                    usedStructured.Add((pe, slot));
                    bindings.Add(new MslBinding(module.ExecutionModel, r.DescSet, r.Binding, slot, 0, 0));
                    break;
                }
                case SpirvResourceKind.Texture:
                case SpirvResourceKind.StorageTexture:
                {
                    var key = (r.DescSet, r.Binding);
                    if (!texByBinding.TryGetValue(key, out var pe))
                        pe = linuxParams.Entries.FirstOrDefault(e => e.Kind == ParamEntry.KindTexture && (e.Slot & 0xFFFF) == r.Binding)
                             ?? throw new InvalidDataException($"shader {label}: no Linux texture for set {r.DescSet} binding {r.Binding}");
                    uint texSlot = nextTex++;
                    uint samplerSlot = 0xFFFFFFFF;
                    uint mslSampler = 0;
                    if (r.IsCombinedSampler)
                    {
                        samplerSlot = nextSamp++;
                        mslSampler = samplerSlot;
                    }
                    else if (module.TextureToSamplerVar.TryGetValue(r.Id, out var samplerVarId) && samplerSlotByVar.TryGetValue(samplerVarId, out var ss))
                        samplerSlot = ss;
                    else if (pe.Sampler != 0xFFFFFFFF)
                    {
                        var sBind = pe.Sampler & 0xFFFF;
                        if (samplerSlotByBinding.TryGetValue(sBind, out var ss2)) samplerSlot = ss2;
                    }
                    else if (nextSamp == 1) samplerSlot = 0;
                    bindings.Add(new MslBinding(module.ExecutionModel, r.DescSet, r.Binding, 0, texSlot, mslSampler));
                    usedTextures.Add((pe, texSlot, samplerSlot));
                    texSlots[r.Id] = (texSlot, samplerSlot, pe);
                    break;
                }
                case SpirvResourceKind.Sampler:
                    bindings.Add(new MslBinding(module.ExecutionModel, r.DescSet, r.Binding, 0, 0, samplerSlotByVar[r.Id]));
                    break;
            }
        }

        var msl = _compiler.CompileMsl(spirv, module.ExecutionModel, "xlatMtlMain", bindings, flipVertexY: flipVertexY && module.ExecutionModel == 0);
        if (module.ExecutionModel == 0) msl = msl.Replace("[[position]]", "[[position, invariant]]");

        var outProgram = new ProgramEntry
        {
            GpuProgramType = module.ExecutionModel == 0 ? 23u : 24u,
            Keywords = [.. linuxProgram.Keywords],
            Code = ProgramEntry.BuildMetalCode(msl),
        };
        if (module.ExecutionModel == 0)
        {
            outProgram.SourceMap = linuxProgram.SourceMap;
            outProgram.Channels = vertexChannels is not null
                ? [.. vertexChannels]
                : linuxProgram.Channels.OrderBy(c => c.Target).ToList();
        }
        else
        {
            outProgram.SourceMap = 0;
            outProgram.Channels = [];
        }

        // Build the Metal parameter table for this stage.
        var outParams = new ShaderParameterBlob();
        foreach (var (name, slot) in usedBuffers)
        {
            ParamConstantBuffer cb;
            if (overrideBufferNames.TryGetValue(name, out var overridden)) cb = CloneBuffer(overridden);
            else
            {
                cb = linuxParams.Buffers.FirstOrDefault(b => b.Name == name)
                     ?? common.ConstantBuffers.FirstOrDefault(c => c.Buffer.Name == name).Buffer
                     ?? throw new InvalidDataException($"shader {label}: parameter blob has binding {name} but no buffer record");
                cb = CloneBuffer(cb);
            }
            cb.Name = MetalCbName(name, module.ExecutionModel);
            outParams.Buffers.Add(cb);
        }
        // Textures first, then explicit samplers, then buffer bindings (matches Unity's layout).
        foreach (var (pe, slot, sampler) in usedTextures)
        {
            outParams.Entries.Add(new ParamEntry { Name = pe.Name, Kind = ParamEntry.KindTexture, Slot = slot, Sampler = sampler, Dim = pe.Dim });
        }
        foreach (var (pe, slot) in usedStructured)
        {
            outParams.Entries.Add(new ParamEntry { Name = pe.Name, Kind = pe.Kind, Slot = slot, Extra = pe.Extra });
        }
        foreach (var pe in linuxParams.Entries.Where(e => e.Kind == ParamEntry.KindSampler))
        {
            var key = DecodeSlot(pe.Slot);
            if (module.Resources.Any(r => r.Kind == SpirvResourceKind.Sampler && r.DescSet == key.Set && r.Binding == key.Bind))
            {
                // Find its Metal sampler slot.
                var r = module.Resources.First(r => r.Kind == SpirvResourceKind.Sampler && r.DescSet == key.Set && r.Binding == key.Bind);
                outParams.Entries.Add(new ParamEntry { Name = pe.Name, Kind = pe.Kind, Slot = samplerSlotByVar[r.Id], Extra = pe.Extra });
            }
        }
        foreach (var (name, slot) in usedBuffers)
        {
            outParams.Entries.Add(new ParamEntry { Name = MetalCbName(name, module.ExecutionModel), Kind = ParamEntry.KindBufferBinding, Slot = slot, Extra = 0 });
        }
        var extraName = linuxParams.ExtraRecords.Count > 0 ? linuxParams.ExtraName : common.ExtraName;
        var extraRecords = linuxParams.ExtraRecords.Count > 0 ? linuxParams.ExtraRecords : common.ExtraRecords;
        if (extraRecords.Count > 0 && usedBuffers.Any(b => b.Name.StartsWith("UnityInstancing", StringComparison.Ordinal)))
        {
            outParams.ExtraName = extraName;
            outParams.ExtraRecords = extraRecords.Select(r => r.ToArray()).ToList();
        }
        return new StageOutput(module.ExecutionModel, outProgram.GpuProgramType, outProgram, outParams);
    }

    private static ParamConstantBuffer CloneBuffer(ParamConstantBuffer cb) => new()
    {
        Name = cb.Name,
        Size = cb.Size,
        Fields = cb.Fields.Select(f => new ParamField
        {
            Name = f.Name, Kind = f.Kind, Rows = f.Rows, Columns = f.Columns, Matrix = f.Matrix, ArraySize = f.ArraySize, Offset = f.Offset
        }).ToList(),
        Structs = cb.Structs.Select(s => new ParamStruct
        {
            Name = s.Name, Offset = s.Offset, ArraySize = s.ArraySize, Size = s.Size,
            Members = s.Members.Select(m => new ParamField
            {
                Name = m.Name, Kind = m.Kind, Rows = m.Rows, Columns = m.Columns, Matrix = m.Matrix, ArraySize = m.ArraySize, Offset = m.Offset
            }).ToList()
        }).ToList()
    };

    private static void ClearPlayerPrograms(AssetTypeValueField prog)
    {
        var psp = prog["m_PlayerSubPrograms"];
        if (!psp.IsDummy) psp["Array"].Children.Clear();
        var pbi = prog["m_ParameterBlobIndices"];
        if (!pbi.IsDummy) pbi["Array"].Children.Clear();
    }

    private static CommonParams ReadCommonParams(AssetTypeValueField pass)
    {
        var result = new CommonParams();
        var names = new Dictionary<int, string>();
        var ni = pass["m_NameIndices"];
        if (!ni.IsDummy)
        {
            foreach (var pair in ni["Array"].Children)
            {
                if (pair.IsDummy) continue;
                int idx = pair["second"].AsInt;
                names[idx] = pair["first"].AsString;
            }
        }
        string NameOf(AssetTypeValueField f, string field) => names.TryGetValue(f[field].AsInt, out var n) ? n : "";

        void ReadSource(AssetTypeValueField prog)
        {
            if (prog.IsDummy) return;
            var cp = prog["m_CommonParameters"];
            if (cp.IsDummy) return;
            foreach (var t in cp["m_TextureParams"]["Array"].Children)
            {
                var name = NameOf(t, "m_NameIndex");
                if (name.Length == 0) continue;
                var (set, bind) = DecodeCommonSlot(t["m_Index"].AsInt, false);
                int sampler = t["m_SamplerIndex"].AsInt;
                result.Textures.Add(new ParamEntry
                {
                    Name = name, Kind = ParamEntry.KindTexture, Slot = (set << 16) | bind,
                    Sampler = sampler < 0 ? 0xFFFFFFFF : (uint)sampler,
                    Dim = (uint)(t["m_Dim"].AsInt * 2)
                });
            }
            foreach (var t in cp["m_BufferParams"]["Array"].Children)
            {
                var name = NameOf(t, "m_NameIndex");
                if (name.Length == 0) continue;
                var (set, bind) = DecodeCommonSlot(t["m_Index"].AsInt, true);
                result.StructuredBuffers.Add(new ParamEntry
                {
                    Name = name, Kind = ParamEntry.KindStructuredBuffer, Slot = (set << 16) | bind,
                    Extra = t["m_ArraySize"].AsUInt
                });
            }
            var bindings = new Dictionary<int, uint>();
            foreach (var b in cp["m_ConstantBufferBindings"]["Array"].Children)
                bindings[b["m_NameIndex"].AsInt] = (uint)b["m_Index"].AsInt;
            foreach (var cb in cp["m_ConstantBuffers"]["Array"].Children)
            {
                var name = NameOf(cb, "m_NameIndex");
                if (name.Length == 0) continue;
                var buf = new ParamConstantBuffer { Name = name, Size = cb["m_Size"].AsUInt };
                foreach (var vp in cb["m_VectorParams"]["Array"].Children)
                    buf.Fields.Add(new ParamField
                    {
                        Name = NameOf(vp, "m_NameIndex"), Kind = (uint)vp["m_Type"].AsInt, Rows = 1, Columns = (uint)vp["m_Dim"].AsInt,
                        Matrix = 0, ArraySize = vp["m_ArraySize"].AsUInt, Offset = (uint)vp["m_Index"].AsInt
                    });
                foreach (var mp in cb["m_MatrixParams"]["Array"].Children)
                    buf.Fields.Add(new ParamField
                    {
                        Name = NameOf(mp, "m_NameIndex"), Kind = (uint)mp["m_Type"].AsInt, Rows = (uint)mp["m_RowCount"].AsInt, Columns = 4,
                        Matrix = 1, ArraySize = mp["m_ArraySize"].AsUInt, Offset = (uint)mp["m_Index"].AsInt
                    });
                int nameIdx = cb["m_NameIndex"].AsInt;
                uint rawIndex = bindings.TryGetValue(nameIdx, out var bi) ? bi : 0;
                var (set, bind) = DecodeCommonSlot((int)rawIndex, true);
                var entry = new ParamEntry { Name = name, Kind = ParamEntry.KindBufferBinding, Slot = (set << 16) | bind, Extra = 0 };
                result.ConstantBuffers.Add((entry, buf));
            }
            if (cp["m_Samplers"]["Array"].Children.Count > 0)
                throw new NotSupportedException("shader common parameters contain explicit samplers (not handled yet)");
        }
        ReadSource(pass["progVertex"]);
        ReadSource(pass["progFragment"]);
        return result;
    }

    private static void SetStageProgram(AssetTypeValueField progField, List<StageItem> items,
        AssetTypeValueField pspTemplateField, AssetTypeValueField pbiTemplateField, AssetTypeValueField pbiItemTemplate)
    {
        // Rebuild m_PlayerSubPrograms: 3 hardware tiers with the variants, fourth empty.
        var pspField = progField["m_PlayerSubPrograms"];
        var pspOuter = pspField["Array"];
        var tierTemplate = pspTemplateField["Array"].Children[0];
        pspOuter.Children.Clear();
        for (int tier = 0; tier < 4; tier++)
        {
            var t = ValueBuilder.Clone(tierTemplate);
            var arr = t["Array"];
            arr.Children.Clear();
            if (tier < 3)
                foreach (var item in items)
                    arr.Children.Add(ValueBuilder.Clone(item.Template));
            pspOuter.Children.Add(t);
        }

        var pbiField = progField["m_ParameterBlobIndices"];
        var pbiOuter = pbiField["Array"];
        var pbiTierTemplate = pbiTemplateField["Array"].Children[0];
        pbiOuter.Children.Clear();
        for (int tier = 0; tier < 4; tier++)
        {
            var t = ValueBuilder.Clone(pbiTierTemplate);
            var arr = t["Array"];
            arr.Children.Clear();
            if (tier < 3)
                foreach (var item in items)
                {
                    var v = ValueBuilder.Clone(pbiItemTemplate);
                    v.AsUInt = item.ParamBlob;
                    arr.Children.Add(v);
                }
            pbiOuter.Children.Add(t);
        }
    }
}
