using System.Runtime.InteropServices;

namespace Bonk.Assets.Textures;

/// <summary>
/// Encodes RGBA8 images to ASTC using the astcenc library that ships in the user's Unity installation
/// (Editor/Data/Tools/astcenc-*.so). Each encoder context is single-threaded; use one per worker thread.
/// </summary>
public sealed unsafe class AstcEncoder : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct AstcImage
    {
        public uint DimX, DimY, DimZ;
        public uint DataType; // 0 = U8
        public nint Data;     // void** (array of slice pointers)
    }

    private const uint ProfileLdr = 1;
    private const uint TypeU8 = 0;
    private const int ErrBadBlockSize = 7;

    private delegate* unmanaged[Cdecl]<int, uint, uint, uint, float, uint, nint, int> _configInit;
    private delegate* unmanaged[Cdecl]<nint, uint, nint*, int> _contextAlloc;
    private delegate* unmanaged[Cdecl]<nint, void> _contextFree;
    private delegate* unmanaged[Cdecl]<nint, AstcImage*, uint*, byte*, nuint, uint, int> _compress;
    private delegate* unmanaged[Cdecl]<int, byte*> _errorString;
    private delegate* unmanaged[Cdecl]<nint, byte*, nuint, AstcImage*, uint*, uint, int> _decompress;

    private nint _lib, _config, _context;
    public int BlockX { get; }
    public int BlockY { get; }

    public AstcEncoder(string unityToolsDir, int blockX, int blockY, float quality = 30f, int threads = 1)
    {
        BlockX = blockX; BlockY = blockY;
        var libPath = FindLibrary(unityToolsDir);
        _lib = NativeLibrary.Load(libPath);
        _configInit = (delegate* unmanaged[Cdecl]<int, uint, uint, uint, float, uint, nint, int>)NativeLibrary.GetExport(_lib, "astcenc_config_init");
        _contextAlloc = (delegate* unmanaged[Cdecl]<nint, uint, nint*, int>)NativeLibrary.GetExport(_lib, "astcenc_context_alloc");
        _contextFree = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(_lib, "astcenc_context_free");
        _compress = (delegate* unmanaged[Cdecl]<nint, AstcImage*, uint*, byte*, nuint, uint, int>)NativeLibrary.GetExport(_lib, "astcenc_compress_image");
        _errorString = (delegate* unmanaged[Cdecl]<int, byte*>)NativeLibrary.GetExport(_lib, "astcenc_get_error_string");
        _decompress = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, AstcImage*, uint*, uint, int>)NativeLibrary.GetExport(_lib, "astcenc_decompress_image");
        _config = Marshal.AllocHGlobal(1024);
        var span = new Span<byte>((void*)_config, 1024);
        span.Clear();
        int rc = _configInit((int)ProfileLdr, (uint)blockX, (uint)blockY, 1, quality, 0, _config);
        if (rc != 0) throw new InvalidOperationException($"astcenc_config_init({blockX}x{blockY}) failed ({rc}): {Err(rc)}");
        nint ctx;
        rc = _contextAlloc(_config, (uint)threads, &ctx);
        if (rc != 0) throw new InvalidOperationException($"astcenc_context_alloc failed ({rc}): {Err(rc)}");
        _context = ctx;
    }

    private string Err(int rc)
    {
        var p = _errorString(rc);
        return p == null ? rc.ToString() : Marshal.PtrToStringAnsi((nint)p) ?? rc.ToString();
    }

    private static string FindLibrary(string toolsDir)
    {
        bool avx2 = false, sse42 = true;
        try
        {
            var cpu = File.ReadAllText("/proc/cpuinfo");
            int idx = cpu.IndexOf("flags", StringComparison.Ordinal);
            if (idx >= 0)
            {
                int end = cpu.IndexOf('\n', idx);
                var flags = end > idx ? cpu[idx..end] : cpu[idx..];
                avx2 = flags.Contains(" avx2 ");
                sse42 = flags.Contains(" sse4_2 ");
            }
        }
        catch { }
        var names = avx2 ? new[] { "astcenc-avx2.so", "astcenc-sse42.so", "astcenc-sse2.so" }
            : sse42 ? new[] { "astcenc-sse42.so", "astcenc-sse2.so", "astcenc-avx2.so" }
            : new[] { "astcenc-sse2.so", "astcenc-sse42.so", "astcenc-avx2.so" };
        foreach (var n in names)
        {
            var p = Path.Combine(toolsDir, n);
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException($"no astcenc library in {toolsDir}");
    }

    public int OutputSize(int width, int height) =>
        ((width + BlockX - 1) / BlockX) * ((height + BlockY - 1) / BlockY) * 16;

    public void Encode(byte[] rgba, int width, int height, byte[] output, int outputOffset)
    {
        int size = OutputSize(width, height);
        fixed (byte* inp = rgba)
        fixed (byte* outp = output)
        {
            var slice = stackalloc nint[1];
            slice[0] = (nint)inp;
            var img = new AstcImage { DimX = (uint)width, DimY = (uint)height, DimZ = 1, DataType = TypeU8, Data = (nint)slice };
            uint* swizzle = stackalloc uint[4] { 0, 1, 2, 3 };
            int rc = _compress(_context, &img, swizzle, outp + outputOffset, (nuint)size, 0);
            if (rc != 0) throw new InvalidOperationException($"astcenc_compress_image({width}x{height}) failed ({rc}): {Err(rc)}");
        }
    }

    /// <summary>Decodes an ASTC image (this encoder's block size) back to RGBA8, for checks.</summary>
    public byte[] Decode(byte[] astc, int offset, int width, int height)
    {
        int size = OutputSize(width, height);
        if (offset < 0 || offset + size > astc.Length) throw new ArgumentException($"ASTC {width}x{height} needs {size} bytes at {offset} of {astc.Length}");
        var rgba = new byte[width * height * 4];
        fixed (byte* inp = astc)
        fixed (byte* outp = rgba)
        {
            var slice = stackalloc nint[1];
            slice[0] = (nint)outp;
            var img = new AstcImage { DimX = (uint)width, DimY = (uint)height, DimZ = 1, DataType = TypeU8, Data = (nint)slice };
            uint* swizzle = stackalloc uint[4] { 0, 1, 2, 3 };
            int rc = _decompress(_context, inp + offset, (nuint)size, &img, swizzle, 0);
            if (rc != 0) throw new InvalidOperationException($"astcenc_decompress_image({width}x{height}) failed ({rc}): {Err(rc)}");
        }
        return rgba;
    }

    public void Dispose()
    {
        if (_context != 0) { _contextFree(_context); _context = 0; }
        if (_config != 0) { Marshal.FreeHGlobal(_config); _config = 0; }
        if (_lib != 0) { NativeLibrary.Free(_lib); _lib = 0; }
    }
}
