using System.Runtime.InteropServices;

namespace Bonk.Assets.Textures;

/// <summary>Decodes BC1/BC3/BC7 blocks to RGBA8 using the small bcdec helper compiled once with clang.</summary>
public sealed unsafe class BcnDecoder
{
    private readonly delegate* unmanaged[Cdecl]<int, byte*, int, int, byte*, void> _decode;

    public BcnDecoder()
    {
        var lib = NativeHelper.Load("bonk_bcn", "clang", "bcn_helper.c", ["bcdec.h", "bcn_helper.c"]);
        _decode = (delegate* unmanaged[Cdecl]<int, byte*, int, int, byte*, void>)NativeLibrary.GetExport(lib, "bonk_decode_bcn");
    }

    /// <summary>Decodes a BC image (format: 1=BC1/DXT1, 3=BC3/DXT5, 7=BC7) into width*height*4 RGBA bytes.</summary>
    public byte[] Decode(int format, byte[] src, int srcOffset, int srcLength, int width, int height)
    {
        int need = ((width + 3) / 4) * ((height + 3) / 4) * (format == 1 ? 8 : 16);
        if (srcOffset < 0 || srcLength < need || srcOffset + need > src.Length)
            throw new ArgumentException($"BC{format} {width}x{height} needs {need} bytes, got {srcLength} at {srcOffset} of {src.Length}");
        var dst = new byte[width * height * 4];
        fixed (byte* sp = src)
        fixed (byte* dp = dst)
            _decode(format, sp + srcOffset, width, height, dp);
        return dst;
    }
}
