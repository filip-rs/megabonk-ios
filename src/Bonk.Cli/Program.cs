using Bonk.Cli;

return await Cli.RunAsync(args);

namespace Bonk.Cli
{
    internal static class Cli
    {
        public static async Task<int> RunAsync(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            {
                PrintUsage();
                return args.Length == 0 ? 1 : 0;
            }

            var opts = Options.Parse(args.Skip(1).ToArray());
            try
            {
                return args[0] switch
                {
                    "build" => await BuildCommand.RunAsync(opts),
                    "inspect" => await InspectCommand.RunAsync(opts),
                    "reference" => await ReferenceCommand.RunAsync(opts),
                    "match-runtime" => await MatchRuntimeCommand.RunAsync(opts),
                    "translate" => await TranslateCommand.RunAsync(opts),
                    "loopback" => await LoopbackCommand.RunAsync(opts),
                    "registration" => await RegistrationCommand.RunAsync(opts),
                    "rehost" => await RehostCommand.RunAsync(opts),
                    "ios" => await IosCommand.RunAsync(opts),
                    "assets-dump" => await AssetsDumpCommand.RunAsync(opts),
                    "icon" => await AppIcon.PreviewAsync(opts),
                    _ => Unknown(args[0]),
                };
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or DirectoryNotFoundException or FileNotFoundException or ArgumentException)
            {
                Console.Error.WriteLine($"error: {e.Message}");
                return 2;
            }
        }

        private static int Unknown(string cmd)
        {
            Console.Error.WriteLine($"unknown command '{cmd}'");
            PrintUsage();
            return 1;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("""
                bonkport — builds an iOS app from YOUR OWN installed copy of a Unity IL2CPP game.
                This tool contains no game code or assets; everything is derived from your install at build time.

                usage: bonkport <command> [options]

                commands:
                  build          Everything, from the game install to work/ios/<Name>.ipa: checks prerequisites, then
                                 runs reference, match-runtime, translate and ios (finished steps are skipped).
                                 Options: --icon <image>, --force (redo every step), --unity, --jobs <n>.
                  inspect        Validate a game install and report everything the port pipeline depends on.
                  reference      Unity builds of testproj with the game's Unity version: a Linux IL2CPP player plus a
                                 relink that keeps every libil2cpp function, reference asset bundles (Linux + iOS)
                                 and an iOS export (--force rebuilds them).
                  match-runtime  Name the game's stripped IL2CPP runtime functions against the reference and
                                 split .text into generated code (translate) and runtime (bridge).
                  translate      Translate the generated code from x86-64 to C++ (work/translated).
                  registration   Read the IL2CPP code registration and check every native entry point is translated.
                  loopback       Link the translation into an LD_PRELOAD library that runs it inside the real
                                 Linux player (work/loopback/libbonk_loopback.so).
                  rehost         Build a replacement GameAssembly.so: the translation on a natively compiled
                                 IL2CPP runtime plus a data image (the iOS architecture, run on Linux) in a
                                 player folder (work/rehost/player). Options: --unity <path>, --jobs <n>,
                                 --ref <reference-full GameAssembly.so> (names shared runtime globals).
                  ios            Build the unsigned iOS app (work/ios/<Name>.ipa): translated code for arm64,
                                 the IL2CPP runtime and Unity's iOS player from your Unity install, cross-
                                 compiled on Linux. Options: --data <iOS Data folder>, --sdk <iPhoneOS.sdk>,
                                 --ios-ref <iOS export of testproj>, --name, --bundle-id, --orientation,
                                 --icon <PNG/JPEG> (default: made from the game's Steam artwork).
                  icon           Write the app icon the build would use to work/icon/ (--icon <image> to try your own).

                common options:
                  --game <dir>     Game install folder (default: auto-detect Steam 'Megabonk').
                  --work <dir>     Output/work folder (default: ./work). Never commit its contents.

                inspect options:
                  --survey-text    Also survey the runtime code in .text (slower).

                reference options:
                  --unity <path>   Unity editor executable (default: Unity Hub install of the game's version).
                  --config <name>  IL2CPP compiler configuration: Release (default), Master, Debug.

                translate options:
                  --sample <n>     Translate a random sample of n functions (--seed <s>).
                  --only <a,b>     Translate only the functions starting at these hex addresses.
                  --compile        Compile the output with clang++ (--cxx, --target <triple>, --jobs <n>).
                  --no-comments    Leave out the original instructions as comments.
                  --exact-nan      Reproduce x86 NaN bit patterns exactly (small cost per float op).

                match-runtime options:
                  --ref <a,b>      Reference build folders, comma-separated
                                   (default: <work>/testproj/linux-release,<work>/testproj/reference-full).
                """);
        }
    }

    internal sealed class Options
    {
        public string? Game { get; private set; }
        public string Work { get; private set; } = Path.GetFullPath("work");
        public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);
        public List<string> Positional { get; } = [];
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

        public string? Get(string name) => Values.TryGetValue(name, out var v) ? v : null;

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
                switch (args[i])
                {
                    case "--game": o.Game = Next(); break;
                    case "--work": o.Work = Path.GetFullPath(Next()); break;
                    default:
                        if (!args[i].StartsWith("--")) { o.Positional.Add(args[i]); break; }
                        if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) o.Values[args[i][2..]] = args[++i];
                        else o.Flags.Add(args[i][2..]);
                        break;
                }
            }
            return o;
        }

        public string ResolveGame()
        {
            if (Game is not null) return Game;
            var found = Bonk.Il2Cpp.GameInstall.FindSteamInstalls("Megabonk").ToList();
            if (found.Count == 0) throw new ArgumentException("could not auto-detect the game; pass --game <install dir>");
            return found[0];
        }
    }
}
