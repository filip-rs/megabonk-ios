# bonkport

Play **Megabonk** on your iPhone. `bonkport` turns **your own Steam copy** of the game into an iPhone app (`.ipa`)
that you sideload onto your phone, with touch controls added.

> **This repository contains no game code and no game assets.** Everything game-related is read from your own
> install at build time and written to `work/` (git-ignored). The `.ipa` you build contains the game, so it is for
> your personal use only. Please don't share it. This project is not affiliated with or endorsed by the developers
> of Megabonk.

Curious how it works? See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). In short, the game's code only exists as x86-64
machine code. bonkport translates it to ARM64 and rebuilds the game on Unity's own iOS engine. No Mac, no paid Apple
developer account and no JIT are needed.

## What you need

| | |
|---|---|
| **A Linux PC** (x86-64) | Tested on Arch Linux. About 15 GB free disk space (Unity ~9 GB, the build ~6 GB). The first build takes about 20–30 minutes on a 16-thread PC; rebuilds about 5. |
| **Megabonk on Steam, Linux version** | Steam on Linux installs it by default. Don't force Proton for it. |
| **Unity 2023.2.22f1** (the exact version the game was made with) | Free. Install [Unity Hub](https://unity.com/download) and sign in with a free Unity account (it needs an active Personal license: Hub → Preferences → Licenses). Then open `unityhub://2023.2.22f1/6b19bf4f8115` (or Hub → Installs → Install Editor → Archive). Add the modules **Linux Build Support (IL2CPP)** and **iOS Build Support**. bonkport uses Unity's iOS engine and runtime from your install, and builds a small test project of its own with it. |
| **Build tools** | .NET 10 SDK, clang + lld + LLVM tools, glslang, zip, xz.<br>Arch: `sudo pacman -S dotnet-sdk clang lld llvm glslang zip xz`<br>Debian/Ubuntu: `sudo apt install dotnet-sdk-10.0 clang lld llvm glslang-tools zip xz-utils` (a recent LLVM; tested with 23) |
| **Apple's iPhoneOS SDK** | Comes from Xcode, so it's fetched on a GitHub macOS runner (free GitHub account). See [step 2](#2-get-the-iphoneos-sdk). |
| **An iPhone** | 64-bit, iOS 15 or newer. Tested on an iPhone 15 Pro. Needs about 1 GB free. |
| **A way to sideload** | [AltStore](https://altstore.io) with a free Apple ID (needs a Windows PC or Mac to run AltServer), or [SideStore](https://sidestore.io). See [Install on your iPhone](#install-on-your-iphone). |

## Build

### 1. Get the code

```sh
git clone https://github.com/filip-rs/megabonk-ios.git
cd megabonk-ios
```

### 2. Get the iPhoneOS SDK

The SDK is part of Xcode and may not be redistributed, so you fetch your own copy once, from a **private** repository
(artifacts of public repositories can be downloaded by anyone; the workflow refuses to run in one):

1. Create a new **private** repository on GitHub and add [`.github/workflows/ios-sdk.yml`](.github/workflows/ios-sdk.yml)
   from this repository to it (same path).
2. In that repository, open **Actions → ios-sdk → Run workflow**. It takes about 5 minutes.
3. Download the `ios-sdk` artifact from the finished run and put it (the `.zip`, or the files in it) into `work/ios-sdk/`
   here. With the GitHub CLI: `gh run download -R <you>/<repo> --name ios-sdk --dir work/ios-sdk`.

The build unpacks it. If you have a Mac with Xcode, you can instead copy `$(xcrun --sdk iphoneos --show-sdk-path)` to
`work/ios-sdk/iPhoneOS.sdk`, and `libclang_rt.ios.a` (in Xcode's toolchain, `usr/lib/clang/*/lib/darwin/`) to `work/ios-sdk/`.

### 3. Build the app

```sh
dotnet run -c Release --project src/Bonk.Cli -- build
```

This checks that everything above is in place and tells you what's missing. Then it builds `work/ios/Megabonk.ipa`.
It finds the game in your Steam libraries (`--game <folder>` if it's somewhere else). When the game updates on Steam,
run the same command again.

The app icon is made from the game's Steam artwork (the library capsule and logo, from your Steam client's cache or
Steam's public CDN). To use your own picture, add `--icon <image.png|jpg>`, or preview it first with
`dotnet run -c Release --project src/Bonk.Cli -- icon`.

On a machine with little RAM, add `--jobs 4` to compile fewer files at once.

## Install on your iPhone

The `.ipa` is **unsigned**. Your sideloading tool signs it with your own Apple ID or certificate.

**AltStore (free Apple ID)**
1. Install AltServer on a Windows PC or Mac and AltStore on your iPhone, following [altstore.io](https://altstore.io)
   (use AltStore **Classic**; AltStore PAL can't install your own `.ipa` files).
2. On the iPhone, enable **Settings → Privacy & Security → Developer Mode** (iOS 16 and newer) and restart.
3. Copy `Megabonk.ipa` to the phone (AirDrop, iCloud Drive, a cable, ...). In AltStore, go to **My Apps → +** and pick it.
4. With a free Apple ID the app expires after 7 days. AltStore refreshes it when your phone and AltServer are on the
   same Wi-Fi, or tap **Refresh All**. Free accounts can have 3 sideloaded apps at once (AltStore counts as one).

**SideStore** works the same way but refreshes on the phone itself, without a computer, once it's set up. Its setup
also works from Linux: see [sidestore.io](https://sidestore.io).

**Other signers** (a paid developer account, or on-device signing apps with your own certificate) work too. Any tool
that accepts an unsigned `.ipa` will do.

## Playing

- In a run: **left thumb** joystick to move, **drag on the right** to turn the camera, buttons for **JUMP**, **SLIDE**,
  **E** (interact), **II** (pause) and **MAP** (hold). In menus, just tap.
- A Bluetooth keyboard works with the game's normal PC keys.
- Saves live in the app. In the Files app, under **On My iPhone → Megabonk**, you'll also find `player.log`, which is
  handy for bug reports.
- Steam features (achievements, leaderboards, cloud saves) are unavailable; the game runs offline.

## For developers

`dotnet run -c Release --project src/Bonk.Cli -- --help` lists the individual steps (`inspect`, `reference`,
`match-runtime`, `translate`, `ios`, ...) that `build` runs, plus a Linux test mode that runs the translated game on
your PC. [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) explains the design. `dotnet test -c Release` runs the tests.
A pre-commit hook (`git config core.hooksPath tools/git-hooks`) rejects binaries and Unity/IL2CPP files, so game
data can't be committed by accident.

## License

bonkport is MIT licensed (see [LICENSE](LICENSE)). The vendored decoders keep their own licenses: bcdec (MIT/Unlicense)
and Unity's crunch fork (zlib, see `src/Bonk.Assets/Textures/crunch/LICENSE.txt`). The license covers this tool only.
Megabonk, its code and its assets belong to their owners and are never part of this repository.
