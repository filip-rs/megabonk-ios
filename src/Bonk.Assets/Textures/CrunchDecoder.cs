using System.Runtime.InteropServices;

namespace Bonk.Assets.Textures;

/// <summary>
/// Unpacks Unity's crunched textures (DXT1Crunched/DXT5Crunched) to plain DXT blocks with the crunch decoder of
/// Unity's fork (crunch/crn_decomp.h), compiled once with clang++.
/// </summary>
public sealed unsafe class CrunchDecoder
{
    public readonly record struct Info(int Width, int Height, int Levels, int Faces, int BytesPerBlock, int Format)
    {
        /// <summary>crunch's crn_format: 0 is DXT1, 2 is DXT5.</summary>
        public int BcFormat => Format switch { 0 => 1, 2 => 3, _ => 0 };
    }

    private readonly delegate* unmanaged[Cdecl]<byte*, uint, uint*, uint*, uint*, uint*, uint*, uint*, int> _info;
    private readonly delegate* unmanaged[Cdecl]<byte*, uint, uint, byte*, uint, int> _unpack;

    public CrunchDecoder()
    {
        var lib = NativeHelper.Load("bonk_crunch", "clang++", "crunch_helper.cpp",
            ["crunch_helper.cpp", "crn_decomp.h", "crn_defs.h", "crnlib.h"], "-fno-strict-aliasing");
        _info = (delegate* unmanaged[Cdecl]<byte*, uint, uint*, uint*, uint*, uint*, uint*, uint*, int>)NativeLibrary.GetExport(lib, "bonk_crunch_info");
        _unpack = (delegate* unmanaged[Cdecl]<byte*, uint, uint, byte*, uint, int>)NativeLibrary.GetExport(lib, "bonk_crunch_unpack_level");
    }

    public Info? GetInfo(byte[] data)
    {
        uint w, h, levels, faces, bpb, fmt;
        fixed (byte* p = data)
            if (_info(p, (uint)data.Length, &w, &h, &levels, &faces, &bpb, &fmt) == 0) return null;
        return new Info((int)w, (int)h, (int)levels, (int)faces, (int)bpb, (int)fmt);
    }

    /// <summary>The DXT blocks of one mip level, every face after the other.</summary>
    public byte[] UnpackLevel(byte[] data, Info info, int level)
    {
        int w = Math.Max(1, info.Width >> level), h = Math.Max(1, info.Height >> level);
        var dst = new byte[((w + 3) / 4) * ((h + 3) / 4) * info.BytesPerBlock * info.Faces];
        fixed (byte* sp = data)
        fixed (byte* dp = dst)
            if (_unpack(sp, (uint)data.Length, (uint)level, dp, (uint)dst.Length) == 0)
                throw new InvalidDataException($"crunch: cannot unpack level {level}");
        return dst;
    }
}
