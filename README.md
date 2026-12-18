# bonkport

Builds a sideloadable iOS app (`.ipa`) from **your own installed copy** of Megabonk (Steam, Linux build).

> **This repository contains no game code and no game assets.** `bonkport` reads the files of a game
> install you own, at build time, on your machine, and writes everything derived from them into `work/`
> (git-ignored). The resulting `.ipa` contains the game, so it is for your personal use only. Do not share it.
> A pre-commit hook (`tools/git-hooks/`) rejects binaries and Unity/IL2CPP files to keep it that way.

## How it works (short version)

Megabonk is a Unity 2023.2 **IL2CPP** game: its C# code only ships as x86-64 machine code (`GameAssembly.so`).
iPhones need ARM64, and the original IL is not shipped, so Unity's normal iOS build path can't be used. `bonkport`:

1. **Translates** the managed-code section of `GameAssembly.so` from x86-64 to C++ (static recompilation),
   which is then compiled for `arm64-apple-ios`. It runs on the native iOS IL2CPP runtime and Unity iOS engine
   from *your* Unity installation.
2. **Retargets the assets** for iOS: Metal shaders converted from the build's GLSL, desktop BC textures transcoded to ASTC,
   and the platform fields patched.
3. Adds **touch controls** (joystick, camera drag, action buttons) as a native overlay.
4. **Packages and signs** the app with your certificate and provisioning profile.

There's also a **Linux loopback mode** that runs the translated code inside the real Linux player, so the
translator can be validated on a PC before anything touches a phone. See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Status

| Milestone | State |
|---|---|
| S1 `bonkport inspect`: validate install, survey code/metadata/assets | done |
| S1b Runtime naming: `reference` + `match-runtime` (all runtime functions named, 0 blockers) | done |
| S2 iOS toolchain on Linux (stock Unity iOS player signed + running) | not started |
| S3 Asset retargeting (verified against reference bundles of our own test project) | done |
| S4a Translator core: all 253k generated functions translate + compile; differential tests pass | done |
| S4b Differential tests also on arm64 (qemu); Linux loopback: testproj fully translated, output identical to native | done |
| M1 Megabonk in Linux loopback, 100% translated | done (played a round) |
| M1.5 Re-host: translation on a natively compiled libil2cpp + data image (iOS architecture on Linux); testproj identical to native | done, game run pending |
| M1.6 Typed crossings (iOS boundary): strict mode, testproj identical; game reaches the title screen with every crossing typed | done |
| S2a iOS SDK via GitHub Actions; arm64-apple-ios compile + link on Linux | done |
| S2b `bonkport ios`: testproj translated + native libil2cpp + Unity iOS player → unsigned IPA, built on Linux | done |
| M2 Boots to menu on iPhone; shaders, compute shaders and textures converted | done (plays a round) |
| M3 Playable with touch controls (joystick, camera drag, jump/slide/interact/pause) | built, device test pending |

## Requirements

- Linux (macOS should work too) with **.NET 10 SDK**, **clang + lld** (LLVM), cmake, ninja
- Megabonk installed through Steam (**Linux build**)
- Unity Hub + **Unity 2023.2.22f1** with the **iOS Build Support** and **Linux Build Support (IL2CPP)** modules
- For the iOS build: the iPhoneOS SDK, fetched by the `ios-sdk` GitHub Actions workflow (macOS runner, no game files
  involved): `gh workflow run ios-sdk.yml`, then `gh run download --name ios-sdk --dir work/ios-sdk` and unpack it
  there. The IPA is built unsigned; sign it on your device.

Arch Linux: `sudo pacman -S dotnet-sdk lld`

## Usage

```sh
dotnet build -c Release
dotnet run -c Release --project src/Bonk.Cli -- inspect            # auto-detects the Steam install
dotnet run -c Release --project src/Bonk.Cli -- inspect --game /path/to/Megabonk
```

`inspect` prints a summary and writes `work/inspect/report.json` plus lists (imports, icalls, P/Invokes,
mnemonics, external call targets).

```sh
dotnet run -c Release --project src/Bonk.Cli -- reference       # needs Unity <game version> + Linux Build Support (IL2CPP)
dotnet run -c Release --project src/Bonk.Cli -- match-runtime   # names runtime functions, splits translate/bridge
dotnet run -c Release --project src/Bonk.Cli -- translate --compile   # x86-64 → C++ into work/translated (~5 min compile)
dotnet run -c Release --project src/Bonk.Cli -- loopback              # work/loopback/libbonk_loopback.so (LD_PRELOAD)
tools/run-loopback.sh ~/.local/share/Steam/steamapps/common/Megabonk  # backs up saves, runs the player translated
dotnet run -c Release --project src/Bonk.Cli -- registration          # IL2CPP code registration: every native entry point translated?
dotnet run -c Release --project src/Bonk.Cli -- rehost                # GameAssembly.so on a natively built libil2cpp (work/rehost/player)
tools/run-rehost.sh [--ios]                                           # runs the re-hosted player (--ios: simulate iOS, own home folder)
dotnet run -c Release --project src/Bonk.Cli -- ios                   # unsigned IPA in work/ios/<Game>.ipa (converts the game's Data for iOS)
dotnet test -c Release        # parser tests + differential translator tests (needs the host clang++)
```

## Repository layout

```
src/Bonk.Cli          command-line front end (bonkport)
src/Bonk.Elf          ELF64 loader, .eh_frame/.eh_frame_hdr, symbols, PLT/GOT
src/Bonk.Il2Cpp       game install discovery, global-metadata.dat reader
src/Bonk.Assets       Unity serialized files / bundles (retargeting comes later)
src/Bonk.Translator   code survey, runtime matcher, x86-64 → C++ translator (X86/)
runtime/xlat/         header included by translated code: guest CPU state and exact x86 semantics
runtime/              C/C++/ObjC code compiled into the app (bridge, shims, touch overlay, loopback + re-host harnesses)
testproj/             our own tiny Unity project: runtime reference builds + translator test oracle (no game content)
tests/                xunit tests (C++ fixtures compiled with the host clang at test time)
tools/git-hooks/      pre-commit guard against committing game-derived files
```

After cloning, enable the guard: `git config core.hooksPath tools/git-hooks`
