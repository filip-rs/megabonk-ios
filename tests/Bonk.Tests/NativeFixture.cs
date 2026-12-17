using System.Diagnostics;

namespace Bonk.Tests;

/// <summary>Compiles a C/C++ fixture into a shared object with the host clang (once per test run).</summary>
public static class NativeFixture
{
    private static readonly Dictionary<string, string> Built = new();
    private static readonly object Gate = new();

    public static string BuildSharedObject(string fixture, string extraFlags = "-O2")
    {
        lock (Gate)
        {
            var key = fixture + "|" + extraFlags;
            if (Built.TryGetValue(key, out var existing)) return existing;
            var src = Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture);
            var outDir = Path.Combine(Path.GetTempPath(), "bonk-tests-" + Environment.ProcessId);
            Directory.CreateDirectory(outDir);
            var output = Path.Combine(outDir, Path.GetFileNameWithoutExtension(fixture) + $"-{Built.Count}.so");
            var psi = new ProcessStartInfo("clang++", $"{extraFlags} -fPIC -shared -fexceptions -o \"{output}\" \"{src}\"")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidOperationException("clang++ failed: " + err);
            Built[key] = output;
            return output;
        }
    }
}
