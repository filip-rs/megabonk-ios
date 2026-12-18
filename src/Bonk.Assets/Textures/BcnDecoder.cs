using System.Diagnostics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;

namespace Bonk.Assets.Textures;

/// <summary>Decodes BC1/BC3/BC7 blocks to RGBA8 using the small bcdec helper compiled once with clang.</summary>
public sealed unsafe class BcnDecoder
{
    private readonly delegate* unmanaged[Cdecl]<int, byte*, int, int, byte*, void> _decode;

    public BcnDecoder()
    {
        var dir = EnsureHelper();
        var lib = NativeLibrary.Load(Path.Combine(dir, "libbonk_bcn.so"));
        var fn = NativeLibrary.GetExport(lib, "bonk_decode_bcn");
        _decode = (delegate* unmanaged[Cdecl]<int, byte*, int, int, byte*, void>)fn;
    }

    /// <summary>Decodes a BC image (format: 1=BC1/DXT1, 3=BC3/DXT5, 7=BC7) into width*height*4 RGBA bytes.</summary>
    public byte[] Decode(int format, byte[] src, int srcOffset, int srcLength, int width, int height)
    {
        var dst = new byte[width * height * 4];
        fixed (byte* sp = src)
        fixed (byte* dp = dst)
            _decode(format, sp + srcOffset, width, height, dp);
        return dst;
    }

    private static readonly object Gate = new();
    private static string? _cachedDir;

    private static string EnsureHelper()
    {
        lock (Gate)
        {
            if (_cachedDir is not null && File.Exists(Path.Combine(_cachedDir, "libbonk_bcn.so"))) return _cachedDir;
            var asm = typeof(BcnDecoder).Assembly;
            byte[] Read(string name)
            {
                var res = Array.Find(asm.GetManifestResourceNames(), n => n.EndsWith(name, StringComparison.Ordinal))
                          ?? throw new InvalidOperationException($"missing embedded resource {name}");
                using var s = asm.GetManifestResourceStream(res)!;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
            var h = Read("bcdec.h");
            var c = Read("bcn_helper.c");
            var key = Convert.ToHexString(SHA256.HashData([.. h, .. c]))[..16];
            var dir = Path.Combine(Path.GetTempPath(), $"bonkport-bcn-{key}");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "bcdec.h"), h);
            var cPath = Path.Combine(dir, "bcn_helper.c");
            File.WriteAllBytes(cPath, c);
            var soPath = Path.Combine(dir, "libbonk_bcn.so");
            if (!File.Exists(soPath))
            {
                var tmp = soPath + ".tmp";
                var psi = new ProcessStartInfo("clang", $"-shared -fPIC -O2 -o \"{tmp}\" \"{cPath}\" -I \"{dir}\"")
                {
                    RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false
                };
                using var p = Process.Start(psi) ?? throw new InvalidOperationException("could not start clang");
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0) throw new InvalidOperationException($"clang failed building bcdec helper: {err}");
                File.Move(tmp, soPath, true);
            }
            _cachedDir = dir;
            return dir;
        }
    }
}
