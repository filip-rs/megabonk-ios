using System.Runtime.InteropServices;
using Bonk.Elf;

namespace Bonk.Assets.Shaders;

public readonly record struct MslBinding(uint Stage, uint DescSet, uint Binding, uint Buffer, uint Texture, uint Sampler);

/// <summary>
/// Calls the SPIRV-Cross and SMOL-V code built into the user's Unity installation (Data/Tools/UnityShaderCompiler,
/// whose local symbols are in the matching UnityShaderCompiler_s.debug) to decompress Unity's SMOL-V program
/// sections and translate SPIR-V to Metal Shading Language. No extra compiler tooling is required.
/// </summary>
public sealed unsafe class UnityShaderCompiler
{
    public const uint ModelVertex = 0, ModelFragment = 4, ModelGlCompute = 5;

    private const uint OptionFlipVertexY = 4 | 0x01000000;
    private const uint OptionMslVersion = 17 | 0x08000000;
    private const uint OptionMslPlatform = 31 | 0x08000000;

    private readonly nint _handle;
    private readonly delegate* unmanaged[Cdecl]<nint*, int> _contextCreate;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _contextDestroy;
    private readonly delegate* unmanaged[Cdecl]<nint, uint*, nuint, nint*, int> _parseSpirv;
    private readonly delegate* unmanaged[Cdecl]<nint, int, nint, int, nint*, int> _createCompiler;
    private readonly delegate* unmanaged[Cdecl]<nint, nint*, int> _createOptions;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, uint, int> _setUInt;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, int> _installOptions;
    private readonly delegate* unmanaged[Cdecl]<nint, nint*, int> _compile;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*> _lastError;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, byte*, uint, int> _renameEntryPoint;
    private readonly delegate* unmanaged[Cdecl]<nint, MslBinding*, int> _addResourceBinding;
    private readonly delegate* unmanaged[Cdecl]<byte*, nuint, nuint> _smolvDecodedSize;
    private readonly delegate* unmanaged[Cdecl]<byte*, nuint, byte*, nuint, uint, byte> _smolvDecode;

    public string ToolsDir { get; }

    public UnityShaderCompiler(string unityToolsDir)
    {
        ToolsDir = unityToolsDir;
        var exe = Path.Combine(unityToolsDir, "UnityShaderCompiler");
        var debug = Path.Combine(unityToolsDir, "UnityShaderCompiler_s.debug");
        if (!File.Exists(exe)) throw new FileNotFoundException($"UnityShaderCompiler not found at {exe}");
        if (!File.Exists(debug)) throw new FileNotFoundException($"UnityShaderCompiler_s.debug not found at {debug} (needed to locate SPIRV-Cross/SMOL-V symbols)");
        var symbols = new Dictionary<string, ulong>();
        foreach (var s in ElfFile.Load(debug).Symbols)
            if (s.IsDefined && s.Value != 0) symbols.TryAdd(s.Name, s.Value);
        _handle = NativeLibrary.Load(exe);
        ulong baseAddr = 0;
        foreach (var line in File.ReadLines("/proc/self/maps"))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 6) continue;
            if (parts[2] == "00000000" && parts[5].EndsWith("/UnityShaderCompiler", StringComparison.Ordinal))
            {
                baseAddr = Convert.ToUInt64(parts[0].Split('-')[0], 16);
                break;
            }
        }
        if (baseAddr == 0) throw new InvalidOperationException($"could not find the load address of {exe}");

        nint F(string name) => symbols.TryGetValue(name, out var v) ? (nint)(baseAddr + v) : throw new MissingMemberException($"UnityShaderCompiler has no symbol {name}");
        _contextCreate = (delegate* unmanaged[Cdecl]<nint*, int>)F("spvc_context_create");
        _contextDestroy = (delegate* unmanaged[Cdecl]<nint, void>)F("spvc_context_destroy");
        _parseSpirv = (delegate* unmanaged[Cdecl]<nint, uint*, nuint, nint*, int>)F("spvc_context_parse_spirv");
        _createCompiler = (delegate* unmanaged[Cdecl]<nint, int, nint, int, nint*, int>)F("spvc_context_create_compiler");
        _createOptions = (delegate* unmanaged[Cdecl]<nint, nint*, int>)F("spvc_compiler_create_compiler_options");
        _setUInt = (delegate* unmanaged[Cdecl]<nint, uint, uint, int>)F("spvc_compiler_options_set_uint");
        _installOptions = (delegate* unmanaged[Cdecl]<nint, nint, int>)F("spvc_compiler_install_compiler_options");
        _compile = (delegate* unmanaged[Cdecl]<nint, nint*, int>)F("spvc_compiler_compile");
        _lastError = (delegate* unmanaged[Cdecl]<nint, byte*>)F("spvc_context_get_last_error_string");
        _renameEntryPoint = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, uint, int>)F("spvc_compiler_rename_entry_point");
        _addResourceBinding = (delegate* unmanaged[Cdecl]<nint, MslBinding*, int>)F("spvc_compiler_msl_add_resource_binding");
        _smolvDecodedSize = (delegate* unmanaged[Cdecl]<byte*, nuint, nuint>)F("_ZN5smolv20GetDecodedBufferSizeEPKvm");
        _smolvDecode = (delegate* unmanaged[Cdecl]<byte*, nuint, byte*, nuint, uint, byte>)F("_ZN5smolv6DecodeEPKvmPvmj");
    }

    public byte[] DecodeSmolv(byte[] compressed)
    {
        fixed (byte* p = compressed)
        {
            nuint n = _smolvDecodedSize(p, (nuint)compressed.Length);
            if (n == 0) throw new InvalidDataException("SMOL-V stream has no decoded size");
            var output = new byte[(int)n];
            fixed (byte* o = output)
            {
                if (_smolvDecode(p, (nuint)compressed.Length, o, n, 0) == 0)
                    throw new InvalidDataException("SMOL-V decode failed");
            }
            if (!SpirvModule.LooksLikeSpirv(output)) throw new InvalidDataException("SMOL-V output is not SPIR-V");
            return output;
        }
    }

    public string CompileMsl(byte[] spirv, uint executionModel, string metalEntryName, IReadOnlyList<MslBinding> bindings, uint mslVersion = 22000, bool flipVertexY = false)
    {
        if (!SpirvModule.LooksLikeSpirv(spirv)) throw new InvalidDataException("not a SPIR-V module");
        var words = new uint[spirv.Length / 4];
        for (int i = 0; i < words.Length; i++) words[i] = BitConverter.ToUInt32(spirv, i * 4);
        nint ctx = 0;
        try
        {
            if (_contextCreate(&ctx) != 0) throw new InvalidOperationException("SPIRV-Cross context creation failed");
            nint ir;
            int rc;
            fixed (uint* wp = words)
                rc = _parseSpirv(ctx, wp, (nuint)words.Length, &ir);
            if (rc != 0) throw new InvalidOperationException($"SPIRV-Cross parse failed ({rc}): {LastError(ctx)}");
            nint compiler;
            rc = _createCompiler(ctx, 3 /* MSL */, ir, 1 /* take ownership */, &compiler);
            if (rc != 0) throw new InvalidOperationException($"SPIRV-Cross MSL compiler failed ({rc}): {LastError(ctx)}");
            nint options;
            rc = _createOptions(compiler, &options);
            if (rc != 0) throw new InvalidOperationException($"SPIRV-Cross options failed ({rc}): {LastError(ctx)}");
            _setUInt(options, OptionFlipVertexY, flipVertexY ? 1u : 0u);
            _setUInt(options, OptionMslVersion, mslVersion);
            _setUInt(options, OptionMslPlatform, 0 /* iOS */);
            rc = _installOptions(compiler, options);
            if (rc != 0) throw new InvalidOperationException($"SPIRV-Cross install options failed ({rc}): {LastError(ctx)}");
            // Rename the SPIR-V entry point to the name Unity's Metal loader looks up.
            var oldName = Marshal.StringToHGlobalAnsi(GetEntryPointName(words));
            var newName = Marshal.StringToHGlobalAnsi(metalEntryName);
            try
            {
                rc = _renameEntryPoint(compiler, (byte*)oldName, (byte*)newName, executionModel);
                if (rc != 0) throw new InvalidOperationException($"SPIRV-Cross rename entry point failed ({rc}): {LastError(ctx)}");
            }
            finally { Marshal.FreeHGlobal(oldName); Marshal.FreeHGlobal(newName); }
            foreach (var b in bindings)
            {
                var mb = b;
                rc = _addResourceBinding(compiler, &mb);
                if (rc != 0) throw new InvalidOperationException($"SPIRV-Cross MSL resource binding failed ({rc}): {LastError(ctx)}");
            }
            nint src;
            rc = _compile(compiler, &src);
            if (rc != 0) throw new InvalidOperationException($"SPIRV-Cross MSL compile failed ({rc}): {LastError(ctx)}");
            return Marshal.PtrToStringUTF8(src) ?? "";
        }
        finally
        {
            if (ctx != 0) _contextDestroy(ctx);
        }
    }

    private string LastError(nint ctx)
    {
        var p = _lastError(ctx);
        return p == null ? "(no error message)" : Marshal.PtrToStringUTF8((nint)p) ?? "(no error message)";
    }

    private static string GetEntryPointName(uint[] words)
    {
        for (int i = 5; i < words.Length;)
        {
            int op = (int)(words[i] & 0xFFFF);
            int count = (int)(words[i] >> 16);
            if (count == 0 || i + count > words.Length) break;
            if (op == 15)
            {
                var bytes = new byte[(count - 3) * 4];
                for (int k = 0; k < count - 3; k++) BitConverter.TryWriteBytes(bytes.AsSpan(k * 4), words[i + 3 + k]);
                int end = Array.IndexOf(bytes, (byte)0);
                return System.Text.Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end);
            }
            i += count;
        }
        return "main";
    }
}
