using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Bonk.Assets.Textures;

/// <summary>
/// Builds a small native helper library from sources embedded in this assembly (compiled once with the host clang,
/// cached in the temp folder by content hash) and loads it.
/// </summary>
internal static class NativeHelper
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, IntPtr> Loaded = [];

    /// <param name="name">Library name (lib{name}.so).</param>
    /// <param name="compiler">clang or clang++.</param>
    /// <param name="main">The embedded source to compile; the other resources are written next to it (headers).</param>
    /// <param name="resources">Embedded resource file names (matched by suffix), main included.</param>
    /// <param name="flags">Extra compiler flags.</param>
    public static IntPtr Load(string name, string compiler, string main, string[] resources, string flags = "")
    {
        lock (Gate)
        {
            if (Loaded.TryGetValue(name, out var cached)) return cached;
            var asm = typeof(NativeHelper).Assembly;
            var files = resources.ToDictionary(r => r, r =>
            {
                var res = Array.Find(asm.GetManifestResourceNames(), n => n.EndsWith(r, StringComparison.Ordinal))
                          ?? throw new InvalidOperationException($"missing embedded resource {r}");
                using var s = asm.GetManifestResourceStream(res)!;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            });
            var key = Convert.ToHexString(SHA256.HashData([.. files.OrderBy(f => f.Key, StringComparer.Ordinal).SelectMany(f => f.Value), .. System.Text.Encoding.UTF8.GetBytes(compiler + flags)]))[..16];
            var dir = Path.Combine(Path.GetTempPath(), $"bonkport-{name}-{key}");
            var soPath = Path.Combine(dir, $"lib{name}.so");
            if (!File.Exists(soPath))
            {
                Directory.CreateDirectory(dir);
                foreach (var (file, bytes) in files) File.WriteAllBytes(Path.Combine(dir, file), bytes);
                var tmp = soPath + $".{Environment.ProcessId}.tmp";
                var psi = new ProcessStartInfo(compiler, $"-shared -fPIC -O2 -w {flags} -o \"{tmp}\" \"{Path.Combine(dir, main)}\" -I \"{dir}\"")
                {
                    RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false
                };
                using var p = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {compiler}");
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0) throw new InvalidOperationException($"{compiler} failed building {name}: {err}");
                File.Move(tmp, soPath, true);
            }
            var lib = NativeLibrary.Load(soPath);
            Loaded[name] = lib;
            return lib;
        }
    }
}
