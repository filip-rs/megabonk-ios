using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Bonk.Il2Cpp;
using StbImageSharp;

namespace Bonk.Cli;

/// <summary>
/// The app's home screen icon, made at build time; the repository holds no artwork. In order of preference:
///   1. an image the user passes (--icon, PNG or JPEG);
///   2. the game's own Steam artwork: the library capsule (center square) with the game's logo over it, from the Steam
///      client's local cache, otherwise from Steam's public CDN (the request carries nothing but the app ID);
///   3. the game's window icon from its Data folder.
/// Written as loose PNGs named in Info.plist (an asset catalog would need Xcode's actool).
/// </summary>
internal static partial class AppIcon
{
    private static readonly (string File, int Size)[] Files =
    [
        ("AppIcon60x60@2x.png", 120), ("AppIcon60x60@3x.png", 180),
        ("AppIcon76x76~ipad.png", 76), ("AppIcon76x76@2x~ipad.png", 152), ("AppIcon83.5x83.5@2x~ipad.png", 167),
    ];

    private const string SteamCdn = "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps";

    /// <summary>Writes the icon files into the app folder and the matching Info.plist keys. Returns where it came from.</summary>
    public static async Task<string?> WriteAsync(GameInstall game, string? userIcon, string appDir, PlistDict info)
    {
        var (icon, source) = await LoadAsync(game, userIcon);
        if (icon is null) return null;
        foreach (var (file, size) in Files)
            await File.WriteAllBytesAsync(Path.Combine(appDir, file), icon.Resize(size, size).EncodePngRgb());
        PlistDict Primary(params string[] names) => new() { ["CFBundlePrimaryIcon"] = new PlistDict { ["CFBundleIconFiles"] = names.Cast<object>().ToList() } };
        info["CFBundleIcons"] = Primary("AppIcon60x60");
        info["CFBundleIcons~ipad"] = Primary("AppIcon60x60", "AppIcon76x76", "AppIcon83.5x83.5");
        info.Remove("CFBundleIconName"); // names an asset catalog icon, which this bundle does not have
        return source;
    }

    /// <summary>bonkport icon: writes the icon files to work/icon so they can be looked at before a build.</summary>
    public static async Task<int> PreviewAsync(Options opts)
    {
        var game = GameInstall.Open(opts.ResolveGame());
        var dir = Path.Combine(opts.Work, "icon");
        Directory.CreateDirectory(dir);
        var source = await WriteAsync(game, opts.Get("icon"), dir, new PlistDict());
        Console.WriteLine(source is null ? "no icon source found; pass --icon <image>" : $"icon from {source}: {dir}");
        return source is null ? 1 : 0;
    }

    private static async Task<(Rgba? Icon, string Source)> LoadAsync(GameInstall game, string? userIcon)
    {
        if (userIcon is not null)
        {
            if (!File.Exists(userIcon)) throw new FileNotFoundException("icon image not found", userIcon);
            var img = Rgba.Decode(await File.ReadAllBytesAsync(userIcon))
                      ?? throw new InvalidDataException($"{userIcon}: not a PNG or JPEG image");
            return (img.CenterSquare().Opaque(), userIcon);
        }
        if (FindAppId(game.Root) is { } appId)
        {
            var (art, source) = FromSteamCache(appId) is { } cached ? (cached, "Steam library cache") : (await FromSteamCdnAsync(appId), "Steam CDN");
            if (art is { } a) return (Compose(a.Capsule, a.Logo), $"{source} (app {appId}): library capsule + logo");
        }
        var windowIcon = Path.Combine(game.DataDir, "Resources", "UnityPlayer.png");
        if (File.Exists(windowIcon) && Rgba.Decode(await File.ReadAllBytesAsync(windowIcon)) is { } wi)
            return (wi.CenterSquare().Opaque(), "the game's window icon");
        return (null, "");
    }

    /// <summary>The square middle of the capsule art, with the logo across the middle (86% of the width).</summary>
    private static Rgba Compose(Rgba capsule, Rgba? logo)
    {
        const int size = 512;
        var icon = capsule.CenterSquare().Resize(size, size);
        if (logo?.Crop(logo.OpaqueBounds()) is { Width: > 0, Height: > 0 } mark)
        {
            int w = (int)(size * 0.86), h = Math.Max(1, (int)Math.Round((double)mark.Height * w / mark.Width));
            icon.Over(mark.Resize(w, h), (size - w) / 2, (size - h) / 2);
        }
        return icon.Opaque();
    }

    /// <summary>The Steam app ID of an install, from the appmanifest whose installdir is the install's folder.</summary>
    internal static string? FindAppId(string installRoot)
    {
        var dir = new DirectoryInfo(installRoot);
        var steamapps = dir.Parent?.Parent; // <library>/steamapps/common/<installdir>
        if (steamapps is null || !steamapps.Exists) return null;
        foreach (var manifest in steamapps.EnumerateFiles("appmanifest_*.acf"))
        {
            var text = File.ReadAllText(manifest.FullName);
            if (InstallDir().Match(text) is { Success: true } m && string.Equals(m.Groups[1].Value, dir.Name, StringComparison.OrdinalIgnoreCase)
                && AppIdField().Match(text) is { Success: true } id)
                return id.Groups[1].Value;
        }
        return null;
    }

    private static (Rgba Capsule, Rgba? Logo)? FromSteamCache(string appId)
    {
        foreach (var root in GameInstall.SteamRoots())
        {
            var cache = Path.Combine(root, "appcache", "librarycache");
            // Current clients: librarycache/<appid>/<hash>/library_capsule.jpg; older ones: <appid>_library_600x900.jpg.
            Rgba? Load(params string[] names)
            {
                var flat = names.Select(n => Path.Combine(cache, $"{appId}_{n}")).Where(File.Exists);
                var nested = Directory.Exists(Path.Combine(cache, appId))
                    ? Directory.EnumerateFiles(Path.Combine(cache, appId), "*", SearchOption.AllDirectories).Where(f => names.Contains(Path.GetFileName(f)))
                    : [];
                return flat.Concat(nested).OrderByDescending(f => new FileInfo(f).Length).Select(f => Rgba.Decode(File.ReadAllBytes(f))).FirstOrDefault(i => i is not null);
            }
            if (Load("library_600x900_2x.jpg", "library_600x900.jpg", "library_capsule.jpg") is { } capsule)
                return (capsule, Load("logo_2x.png", "logo.png"));
        }
        return null;
    }

    private static async Task<(Rgba Capsule, Rgba? Logo)?> FromSteamCdnAsync(string appId)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("bonkport");
        async Task<Rgba?> Get(string file)
        {
            try { return Rgba.Decode(await http.GetByteArrayAsync($"{SteamCdn}/{appId}/{file}")); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return null; }
        }
        var capsule = await Get("library_600x900_2x.jpg") ?? await Get("library_600x900.jpg");
        return capsule is null ? null : (capsule, await Get("logo.png"));
    }

    [GeneratedRegex("\"installdir\"\\s+\"([^\"]+)\"")]
    private static partial Regex InstallDir();

    [GeneratedRegex("\"appid\"\\s+\"(\\d+)\"")]
    private static partial Regex AppIdField();

    /// <summary>A straight-alpha RGBA8 image with the few operations an icon needs.</summary>
    internal sealed class Rgba(int width, int height, byte[] pixels)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public byte[] Pixels { get; } = pixels;

        public static Rgba? Decode(byte[] file)
        {
            try
            {
                var r = ImageResult.FromMemory(file, ColorComponents.RedGreenBlueAlpha);
                return new Rgba(r.Width, r.Height, r.Data);
            }
            catch (Exception) { return null; } // stb reports unsupported or corrupt data with plain exceptions
        }

        public Rgba Crop((int X, int Y, int W, int H) r)
        {
            var px = new byte[r.W * r.H * 4];
            for (int y = 0; y < r.H; y++) Array.Copy(Pixels, ((r.Y + y) * Width + r.X) * 4, px, y * r.W * 4, r.W * 4);
            return new Rgba(r.W, r.H, px);
        }

        public Rgba CenterSquare()
        {
            int s = Math.Min(Width, Height);
            return Crop(((Width - s) / 2, (Height - s) / 2, s, s));
        }

        /// <summary>The bounding box of the pixels that are not (nearly) transparent.</summary>
        public (int X, int Y, int W, int H) OpaqueBounds()
        {
            int minX = Width, minY = Height, maxX = -1, maxY = -1;
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                    if (Pixels[(y * Width + x) * 4 + 3] > 16)
                    {
                        minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                        minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                    }
            return maxX < 0 ? (0, 0, 0, 0) : (minX, minY, maxX - minX + 1, maxY - minY + 1);
        }

        /// <summary>
        /// Separable resampling with a triangle filter widened by the scale factor (area averaging when shrinking,
        /// bilinear when enlarging), in premultiplied alpha so transparent edges don't darken.
        /// </summary>
        public Rgba Resize(int w, int h)
        {
            var src = new float[Width * Height * 4];
            for (int i = 0; i < Width * Height; i++)
            {
                float a = Pixels[i * 4 + 3] / 255f;
                src[i * 4] = Pixels[i * 4] * a; src[i * 4 + 1] = Pixels[i * 4 + 1] * a; src[i * 4 + 2] = Pixels[i * 4 + 2] * a; src[i * 4 + 3] = a * 255f;
            }
            var mid = Pass(src, Width, Height, w, horizontal: true);
            var dst = Pass(mid, w, Height, h, horizontal: false);
            var px = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++)
            {
                float a = dst[i * 4 + 3];
                float inv = a > 0.5f ? 255f / a : 0f;
                px[i * 4] = Clamp(dst[i * 4] * inv); px[i * 4 + 1] = Clamp(dst[i * 4 + 1] * inv); px[i * 4 + 2] = Clamp(dst[i * 4 + 2] * inv);
                px[i * 4 + 3] = Clamp(a);
            }
            return new Rgba(w, h, px);
        }

        private static float[] Pass(float[] src, int sw, int sh, int dn, bool horizontal)
        {
            int sn = horizontal ? sw : sh, other = horizontal ? sh : sw;
            var dst = new float[(horizontal ? dn * sh : sw * dn) * 4];
            double scale = (double)sn / dn, support = Math.Max(1.0, scale);
            for (int d = 0; d < dn; d++)
            {
                double center = (d + 0.5) * scale - 0.5;
                int lo = Math.Max(0, (int)Math.Floor(center - support)), hi = Math.Min(sn - 1, (int)Math.Ceiling(center + support));
                var weights = new double[hi - lo + 1];
                double sum = 0;
                for (int s = lo; s <= hi; s++) sum += weights[s - lo] = Math.Max(0, 1 - Math.Abs(s - center) / support);
                for (int o = 0; o < other; o++)
                    for (int c = 0; c < 4; c++)
                    {
                        double acc = 0;
                        for (int s = lo; s <= hi; s++)
                            acc += weights[s - lo] * src[(horizontal ? o * sw + s : s * sw + o) * 4 + c];
                        dst[(horizontal ? o * dn + d : d * sw + o) * 4 + c] = (float)(acc / sum);
                    }
            }
            return dst;
        }

        /// <summary>Draws another image over this one at (x, y), alpha-blended.</summary>
        public void Over(Rgba top, int x, int y)
        {
            for (int ty = 0; ty < top.Height; ty++)
                for (int tx = 0; tx < top.Width; tx++)
                {
                    int dx = x + tx, dy = y + ty;
                    if (dx < 0 || dy < 0 || dx >= Width || dy >= Height) continue;
                    int s = (ty * top.Width + tx) * 4, d = (dy * Width + dx) * 4;
                    float sa = top.Pixels[s + 3] / 255f, da = Pixels[d + 3] / 255f, oa = sa + da * (1 - sa);
                    for (int c = 0; c < 3; c++)
                        Pixels[d + c] = oa <= 0 ? (byte)0 : Clamp((top.Pixels[s + c] * sa + Pixels[d + c] * da * (1 - sa)) / oa);
                    Pixels[d + 3] = Clamp(oa * 255f);
                }
        }

        /// <summary>
        /// iOS draws an icon's transparent pixels black; fill them with the average color of the opaque border instead,
        /// so an image with rounded corners of its own blends into the system's corner mask.
        /// </summary>
        public Rgba Opaque()
        {
            long r = 0, g = 0, b = 0, n = 0;
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                {
                    bool border = y < Height / 8 || y >= Height * 7 / 8 || x < Width / 8 || x >= Width * 7 / 8;
                    int i = (y * Width + x) * 4;
                    if (!border || Pixels[i + 3] < 250) continue;
                    r += Pixels[i]; g += Pixels[i + 1]; b += Pixels[i + 2]; n++;
                }
            var px = new byte[Width * Height * 4];
            for (int i = 0; i < Width * Height; i++) { px[i * 4] = (byte)(n == 0 ? 0 : r / n); px[i * 4 + 1] = (byte)(n == 0 ? 0 : g / n); px[i * 4 + 2] = (byte)(n == 0 ? 0 : b / n); px[i * 4 + 3] = 255; }
            var canvas = new Rgba(Width, Height, px);
            canvas.Over(this, 0, 0);
            return canvas;
        }

        /// <summary>An opaque 8-bit RGB PNG.</summary>
        public byte[] EncodePngRgb()
        {
            var raw = new byte[(Width * 3 + 1) * Height];
            for (int y = 0; y < Height; y++)
            {
                int o = y * (Width * 3 + 1);
                raw[o] = 0; // filter: none
                for (int x = 0; x < Width; x++)
                {
                    int s = (y * Width + x) * 4;
                    raw[o + 1 + x * 3] = Pixels[s]; raw[o + 2 + x * 3] = Pixels[s + 1]; raw[o + 3 + x * 3] = Pixels[s + 2];
                }
            }
            using var idat = new MemoryStream();
            using (var z = new ZLibStream(idat, CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(raw);
            var ihdr = new byte[13];
            BinaryPrimitives.WriteInt32BigEndian(ihdr, Width);
            BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), Height);
            ihdr[8] = 8; ihdr[9] = 2; // 8-bit, truecolor
            using var png = new MemoryStream();
            png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
            Chunk(png, "IHDR", ihdr);
            Chunk(png, "IDAT", idat.ToArray());
            Chunk(png, "IEND", []);
            return png.ToArray();
        }

        private static void Chunk(Stream s, string type, byte[] data)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
            s.Write(len);
            var typed = new byte[4 + data.Length];
            System.Text.Encoding.ASCII.GetBytes(type, typed);
            data.CopyTo(typed, 4);
            s.Write(typed);
            BinaryPrimitives.WriteUInt32BigEndian(len, Crc32(typed));
            s.Write(len);
        }

        private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
        {
            uint c = (uint)n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            return c;
        }).ToArray();

        private static uint Crc32(byte[] data)
        {
            uint c = 0xFFFFFFFFu;
            foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFFu;
        }

        private static byte Clamp(float v) => (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
    }
}
