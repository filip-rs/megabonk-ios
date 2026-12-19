using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bonk.Il2Cpp;

/// <summary>
/// A Unity IL2CPP standalone build on disk (Linux layout: GameAssembly.so + &lt;Name&gt;_Data/).
/// Only reads; never modifies the install.
/// </summary>
public sealed partial class GameInstall
{
    public required string Root { get; init; }
    public required string DataDir { get; init; }
    public required string GameAssemblyPath { get; init; }
    public required string MetadataPath { get; init; }
    public required string UnityVersion { get; init; }
    public required int SerializedTargetPlatform { get; init; }
    public string? CompanyName { get; init; }
    public string? ProductName { get; init; }
    public string? BuildGuid { get; init; }
    public IReadOnlyList<string> ScriptingAssemblies { get; init; } = [];

    public const int PlatformStandaloneLinux64 = 24;
    public const int PlatformStandaloneWindows64 = 19;
    public const int PlatformiOS = 9;

    public static GameInstall Open(string root)
    {
        root = Path.GetFullPath(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"game folder not found: {root}");

        var dataDir = Directory.EnumerateDirectories(root, "*_Data")
            .FirstOrDefault(d => File.Exists(Path.Combine(d, "globalgamemanagers")))
            ?? throw new InvalidDataException($"{root}: no *_Data directory with globalgamemanagers (not a Unity player build?)");

        var gameAssembly = Path.Combine(root, "GameAssembly.so");
        if (!File.Exists(gameAssembly))
        {
            if (File.Exists(Path.Combine(root, "GameAssembly.dll")))
                throw new NotSupportedException(
                    "This is the Windows build. bonkport needs the Linux build (GameAssembly.so). " +
                    "In Steam: Properties → Compatibility → leave unchecked on Linux, or download the Linux depot with " +
                    "steamcmd '+@sSteamCmdForcePlatformType linux'.");
            if (Directory.Exists(Path.Combine(dataDir, "Managed")))
                throw new NotSupportedException("This is a Mono build (Managed/*.dll); bonkport targets IL2CPP builds.");
            throw new InvalidDataException($"{root}: GameAssembly.so not found");
        }

        var metadata = Path.Combine(dataDir, "il2cpp_data", "Metadata", "global-metadata.dat");
        if (!File.Exists(metadata)) throw new InvalidDataException($"{metadata} not found");

        var (unityVersion, platform) = ReadSerializedHeader(Path.Combine(dataDir, "globalgamemanagers"));

        string? company = null, product = null;
        var appInfo = Path.Combine(dataDir, "app.info");
        if (File.Exists(appInfo))
        {
            var lines = File.ReadAllLines(appInfo);
            company = lines.ElementAtOrDefault(0)?.Trim();
            product = lines.ElementAtOrDefault(1)?.Trim();
        }

        string? buildGuid = null;
        var bootConfig = Path.Combine(dataDir, "boot.config");
        if (File.Exists(bootConfig))
        {
            foreach (var line in File.ReadLines(bootConfig))
                if (line.StartsWith("build-guid=")) buildGuid = line["build-guid=".Length..].Trim();
        }

        var assemblies = new List<string>();
        var sa = Path.Combine(dataDir, "ScriptingAssemblies.json");
        if (File.Exists(sa))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(sa));
            if (doc.RootElement.TryGetProperty("names", out var names))
                assemblies.AddRange(names.EnumerateArray().Select(n => n.GetString() ?? ""));
        }

        return new GameInstall
        {
            Root = root, DataDir = dataDir, GameAssemblyPath = gameAssembly, MetadataPath = metadata,
            UnityVersion = unityVersion, SerializedTargetPlatform = platform,
            CompanyName = company, ProductName = product, BuildGuid = buildGuid, ScriptingAssemblies = assemblies,
        };
    }

    /// <summary>Reads the Unity version and target platform from a serialized-file header (format 22+ and older).</summary>
    public static (string UnityVersion, int TargetPlatform) ReadSerializedHeader(string path)
    {
        using var fs = File.OpenRead(path);
        var head = new byte[256];
        int n = fs.Read(head, 0, head.Length);
        uint version = (uint)(head[8] << 24 | head[9] << 16 | head[10] << 8 | head[11]);
        int pos = version >= 22 ? 48 : 20;
        bool bigEndian = head[version >= 22 ? 16 : 16] != 0;
        int end = Array.IndexOf(head, (byte)0, pos);
        if (end < 0 || end >= n) throw new InvalidDataException($"{path}: cannot read Unity version from header");
        var unityVersion = Encoding.ASCII.GetString(head, pos, end - pos);
        int p = end + 1;
        int platform = bigEndian
            ? head[p] << 24 | head[p + 1] << 16 | head[p + 2] << 8 | head[p + 3]
            : head[p] | head[p + 1] << 8 | head[p + 2] << 16 | head[p + 3] << 24;
        return (unityVersion, platform);
    }

    /// <summary>The Steam client folders on this machine (native, Flatpak, macOS), symlinks resolved.</summary>
    public static IReadOnlyList<string> SteamRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[]
        {
            Path.Combine(home, ".local/share/Steam"),
            Path.Combine(home, ".steam/steam"),
            Path.Combine(home, ".var/app/com.valvesoftware.Steam/.local/share/Steam"),
            Path.Combine(home, "Library/Application Support/Steam"),
        };
        // ~/.steam/steam is usually a symlink to ~/.local/share/Steam; resolve so roots aren't listed twice.
        return candidates.Where(Directory.Exists)
            .Select(link => (Directory.ResolveLinkTarget(link, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(link)).TrimEnd('/'))
            .Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Finds installs of a Steam game folder (e.g. "Megabonk") across all Steam library folders.</summary>
    public static IEnumerable<string> FindSteamInstalls(string folderName)
    {
        var libraries = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in SteamRoots())
        {
            libraries.Add(root);
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            foreach (Match m in VdfPathRegex().Matches(File.ReadAllText(vdf)))
                libraries.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
        }
        foreach (var lib in libraries)
        {
            var candidate = Path.Combine(lib, "steamapps", "common", folderName);
            if (Directory.Exists(candidate)) yield return candidate;
        }
    }

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"")]
    private static partial Regex VdfPathRegex();
}
