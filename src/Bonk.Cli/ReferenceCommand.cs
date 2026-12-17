using System.Diagnostics;
using Bonk.Il2Cpp;

namespace Bonk.Cli;

/// <summary>
/// Builds the runtime reference used by match-runtime: our own testproj as a Linux IL2CPP player with the same
/// Unity version as the game, plus a relinked variant that keeps every libil2cpp function.
/// </summary>
internal static class ReferenceCommand
{
    public static async Task<int> RunAsync(Options opts)
    {
        var game = GameInstall.Open(opts.ResolveGame());
        var unity = opts.Get("unity") ?? FindUnityEditor(game.UnityVersion)
            ?? throw new FileNotFoundException($"Unity {game.UnityVersion} not found; install it with Unity Hub or pass --unity <path to Editor/Unity>");
        var repo = FindRepoRoot();
        var testproj = Path.Combine(repo, "testproj");

        var projVersion = File.ReadLines(Path.Combine(testproj, "ProjectSettings", "ProjectVersion.txt"))
            .FirstOrDefault(l => l.StartsWith("m_EditorVersion:"))?.Split(':', 2)[1].Trim();
        if (projVersion != game.UnityVersion)
            throw new NotSupportedException($"testproj targets Unity {projVersion} but the game uses {game.UnityVersion}; update testproj/ProjectSettings/ProjectVersion.txt");

        var outDir = Path.Combine(opts.Work, "testproj", "linux-release");
        var log = Path.Combine(opts.Work, "testproj", "build-linux-release.log");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        Console.WriteLine($"unity:    {unity}");
        Console.WriteLine($"building: testproj → {outDir} (log: {log})");
        int rc = await Run(unity, testproj,
            "-batchmode", "-nographics", "-quit", "-projectPath", testproj,
            "-executeMethod", "BonkBuild.LinuxIl2Cpp", "-bonkOut", outDir, "-bonkConfig", opts.Get("config") ?? "Release",
            "-logFile", log);
        if (rc != 0 || !File.Exists(Path.Combine(outDir, "GameAssembly.so")))
        {
            Console.Error.WriteLine($"Unity build failed (exit {rc}); see {log}");
            return 4;
        }

        Console.WriteLine("relinking full runtime reference…");
        rc = await Run(Path.Combine(repo, "tools", "relink-full-reference.sh"), repo, testproj, Path.Combine(opts.Work, "testproj", "reference-full"));
        if (rc != 0) return 4;
        Console.WriteLine("reference ready; next: bonkport match-runtime");
        return 0;
    }

    private static async Task<int> Run(string exe, string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = cwd };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"failed to start {exe}");
        await p.WaitForExitAsync();
        return p.ExitCode;
    }

    internal static string? FindUnityEditor(string version)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        [
            Path.Combine(home, "Unity", "Hub", "Editor", version, "Editor", "Unity"),
            Path.Combine("/opt", "unity", "editors", version, "Editor", "Unity"),
            Path.Combine("/Applications", "Unity", "Hub", "Editor", version, "Unity.app", "Contents", "MacOS", "Unity"),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    internal static string FindRepoRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "bonkport.slnx")) && Directory.Exists(Path.Combine(d.FullName, "testproj")))
                    return d.FullName;
        }
        throw new DirectoryNotFoundException("cannot locate the bonkport repository (bonkport.slnx + testproj/)");
    }
}
