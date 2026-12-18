using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace Bonk.Assets.Shaders;

/// <summary>
/// Converts a ComputeShader object built for Linux (its Vulkan renderer variant holds SPIR-V kernels and
/// reflection) into one Metal renderer variant whose kernels are MSL compute functions in Unity's
/// 0xDEADCAFE compute program format, with Metal buffer/texture/sampler binding points.
/// </summary>
public sealed class ComputeShaderConverter
{
    private readonly UnityShaderCompiler _compiler;
    private readonly Action<string> _log;

    public ComputeShaderConverter(UnityShaderCompiler compiler, Action<string>? log = null)
    {
        _compiler = compiler;
        _log = log ?? (_ => { });
    }

    public int Convert(AssetsManager manager, AssetsFileInstance file, TypeTreeDatabase db)
    {
        int count = 0;
        foreach (var info in file.file.AssetInfos)
        {
            if (info.TypeId != 72) continue;
            AssetTypeValueField? bf;
            var meta = file.file.Metadata;
            if (meta.TypeTreeEnabled) bf = manager.GetBaseField(file, info);
            else
            {
                var type = db.Find(72, meta.FindTypeTreeTypeByID(72)?.TypeHash ?? new Hash128());
                if (type is null) continue;
                bf = TypeTreeDatabase.Read(file, info, type);
            }
            if (ConvertCompute(bf, $"{file.name} #{info.PathId}"))
            {
                info.SetNewData(bf);
                count++;
            }
        }
        return count;
    }

    public bool ConvertCompute(AssetTypeValueField root, string label)
    {
        var variants = root["variants"]["Array"];
        AssetTypeValueField? source = null;
        foreach (var v in variants.Children)
        {
            if (v["targetRenderer"].AsInt == 21) { source = v; break; }
        }
        if (source is null)
        {
            _log($"compute {label}: no Vulkan (renderer 21) variant, left unchanged");
            return false;
        }

        // Keep only the source variant, retargeted to Metal (renderer 16).
        variants.Children.Clear();
        variants.Children.Add(source);
        source["targetRenderer"].AsInt = 16;
        source["targetLevel"].AsInt = 0;

        foreach (var kp in source["kernels"]["Array"].Children)
        {
            var uniqueVariants = kp["uniqueVariants"]["Array"].Children;
            foreach (var uv in uniqueVariants)
            {
                var code = uv["code"]["Array"].AsByteArray;
                if (!SpirvModule.LooksLikeSpirv(code))
                {
                    _log($"compute {label} kernel {kp["name"].AsString}: kernel code is not SPIR-V, left unchanged");
                    continue;
                }
                var module = SpirvModule.Parse(code);
                var x = uv["threadGroupSize"]["Array"].Children[0].AsUInt;
                var y = uv["threadGroupSize"]["Array"].Children[1].AsUInt;
                var z = uv["threadGroupSize"]["Array"].Children[2].AsUInt;
                var msl = BuildKernelMsl(uv, kp, module, code, label);
                uv["code"]["Array"].AsByteArray = ProgramEntry.BuildComputeMetalCode(msl, x, y, z);
            }
        }
        return true;
    }

    private string BuildKernelMsl(AssetTypeValueField uv, AssetTypeValueField kp, SpirvModule module, byte[] code, string label)
    {
        // Resource entries in the serialized kernel.
        var cbs = uv["cbs"]["Array"].Children.Select(c => new ResourceRef(c, ResourceKind.Cb)).ToList();
        var textures = uv["textures"]["Array"].Children.Select(c => new ResourceRef(c, ResourceKind.Texture)).ToList();
        var inBuffers = uv["inBuffers"]["Array"].Children.Select(c => new ResourceRef(c, ResourceKind.InBuffer)).ToList();
        var outBuffers = uv["outBuffers"]["Array"].Children.Select(c => new ResourceRef(c,
            c["texDimension"].AsInt >= 0 ? ResourceKind.OutTexture : ResourceKind.OutBuffer)).ToList();
        var builtinSamplers = uv["builtinSamplers"]["Array"].Children.Select(c => new ResourceRef(c, ResourceKind.BuiltinSampler)).ToList();

        var allBufs = cbs.Concat(inBuffers).Concat(outBuffers.Where(r => r.Kind == ResourceKind.OutBuffer)).ToList();
        var allTexs = textures.Concat(outBuffers.Where(r => r.Kind == ResourceKind.OutTexture)).ToList();
        var usedBufs = new HashSet<ResourceRef>();
        var usedTexs = new HashSet<ResourceRef>();
        var usedSamplers = new HashSet<ResourceRef>();
        var samplerSlots = new Dictionary<uint, uint>();
        var bindings = new List<MslBinding>();
        uint nextBuf = 0, nextTex = 0, nextSamp = 0;

        // First assign sampler slots (sampler variables are separate from textures in SPIR-V).
        var samplerVars = module.Resources.Where(r => r.Kind == SpirvResourceKind.Sampler).OrderBy(r => r.Id).ToList();
        foreach (var sv in samplerVars)
        {
            uint slot = nextSamp++;
            samplerSlots[sv.Id] = slot;
            bindings.Add(new MslBinding(module.ExecutionModel, sv.DescSet, sv.Binding, 0, 0, slot));
            var bref = builtinSamplers.FirstOrDefault(b => (b.Field["bindPoint"].AsInt & 0xFFFF) == sv.Binding)
                       ?? (builtinSamplers.Count == 1 && samplerVars.Count == 1 ? builtinSamplers[0] : null);
            if (bref is not null)
            {
                bref.Field["bindPoint"].AsInt = (int)slot;
                usedSamplers.Add(bref);
            }
        }

        foreach (var r in module.Resources)
        {
            switch (r.Kind)
            {
                case SpirvResourceKind.UniformBuffer:
                case SpirvResourceKind.StorageBuffer:
                {
                    ResourceRef? target = null;
                    if (r.Kind == SpirvResourceKind.UniformBuffer)
                        target = FindByName(cbs, r) ?? FindByBinding(cbs, r.Binding);
                    else
                        target = FindByName(allBufs, r) ?? FindByBinding(allBufs, r.Binding);
                    if (target is null) throw new InvalidDataException($"compute {label}: no kernel resource for buffer {r.Name}/{r.TypeName} binding {r.Binding}");
                    uint slot = nextBuf++;
                    target.Field["bindPoint"].AsInt = (int)slot;
                    bindings.Add(new MslBinding(module.ExecutionModel, r.DescSet, r.Binding, slot, 0, 0));
                    usedBufs.Add(target);
                    break;
                }
                case SpirvResourceKind.Texture:
                case SpirvResourceKind.StorageTexture:
                {
                    ResourceRef? target = FindByName(allTexs, r) ?? FindByBinding(allTexs, r.Binding);
                    if (target is null) throw new InvalidDataException($"compute {label}: no kernel resource for texture {r.Name} binding {r.Binding}");
                    uint slot = nextTex++;
                    target.Field["bindPoint"].AsInt = (int)slot;
                    bindings.Add(new MslBinding(module.ExecutionModel, r.DescSet, r.Binding, 0, slot, 0));
                    usedTexs.Add(target);
                    if (module.TextureToSamplerVar.TryGetValue(r.Id, out var svId) && samplerSlots.TryGetValue(svId, out var sampSlot))
                    {
                        var oldSampler = target.Field["samplerBindPoint"].AsInt;
                        if (oldSampler >= 0) target.Field["samplerBindPoint"].AsInt = (int)sampSlot;
                        else
                        {
                            var bsampler = builtinSamplers.FirstOrDefault(b => usedSamplers.Contains(b) || b.Field["bindPoint"].AsInt == (int)sampSlot);
                            if (bsampler is null && usedSamplers.Count == 0) target.Field["samplerBindPoint"].AsInt = (int)sampSlot;
                        }
                    }
                    break;
                }
                case SpirvResourceKind.Sampler:
                    // handled above
                    break;
            }
        }

        // Samplers with no serialized builtinSampler entry: if a texture points at the sampler via its binding, make
        // sure that texture's samplerBindPoint gets the new Metal sampler slot.
        foreach (var kv in module.TextureToSamplerVar)
        {
            if (!samplerSlots.TryGetValue(kv.Value, out var slot)) continue;
            var tvar = module.Resources.FirstOrDefault(r => r.Id == kv.Key);
            if (tvar is null) continue;
            var tref = FindByName(allTexs, tvar) ?? FindByBinding(allTexs, tvar.Binding);
            if (tref is null) continue;
            if (builtinSamplers.Count == 0 && tref.Field["samplerBindPoint"].AsInt >= 0)
                tref.Field["samplerBindPoint"].AsInt = (int)slot;
        }

        return _compiler.CompileMsl(code, module.ExecutionModel, "computeMain", bindings);
    }

    private enum ResourceKind { Cb, Texture, InBuffer, OutBuffer, OutTexture, BuiltinSampler }

    private sealed record ResourceRef(AssetTypeValueField Field, ResourceKind Kind);

    private static ResourceRef? FindByName(IEnumerable<ResourceRef> refs, SpirvResource r)
    {
        var name = r.Name;
        var typeName = r.TypeName;
        foreach (var x in refs)
        {
            if (x.Kind == ResourceKind.BuiltinSampler) continue;
            var n = x.Field["name"].AsString;
            if (n.Length == 0) continue;
            if (name == n || typeName == n) return x;
            if (name.StartsWith(n + "_", StringComparison.Ordinal) || typeName.StartsWith(n + "_", StringComparison.Ordinal)) return x;
        }
        return null;
    }

    private static ResourceRef? FindByBinding(IEnumerable<ResourceRef> refs, uint binding)
    {
        foreach (var x in refs)
        {
            if (x.Kind == ResourceKind.BuiltinSampler)
            {
                if ((x.Field["bindPoint"].AsInt & 0xFFFF) == binding) return x;
                continue;
            }
            uint old = (uint)x.Field["bindPoint"].AsInt;
            if ((old & 0xFFFF) == binding) return x;
        }
        return null;
    }
}
