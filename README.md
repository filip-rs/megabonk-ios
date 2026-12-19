# Megabonk for iOS

Play **Megabonk** on iPhone. `bonkport` turns your Steam copy of megabonk into an iPhone app (`.ipa`)
that you sideload onto your phone, with added touch controls.

![Megabonk running on an iPhone 15 Pro with touch controls](docs/screenshot.jpg)

> **There is no code from the game in this repo!** Everything game-related is read from your own
> install at build time and written to `work/` (git-ignored). The `.ipa` you build contains the game, so it is for
> your personal use only. Please don't share it. This project is not affiliated with or endorsed by Vedinad/Danidev

Curious how it works? See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). tldr: the game code exists as x86-64
machine code and bonkport translates it to ARM64 and rebuilds the game with Unity's iOS engine. JIT is not needed.

#### Quick warning

This is relatively complicated to set up, currently I only support linux, it needs a lot of storage. However the game runs great.
Have fun.

## What you need

|                                               |                                                                                                                                                                                                                                                                                                                                                                                                 |
| --------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **A Linux PC** (x86-64)                       | I tested on arch linux. About 15 GB free disk space (Unity ~9 GB, the build ~6 GB). The first build took about 20–30 minutes on a ryzen 7 laptop for me.                                                                                                                                                                                                                                        |
| **Megabonk on Steam, Linux version**          | Steam on Linux installs it by default. Don't force Proton for it.                                                                                                                                                                                                                                                                                                                               |
| **Unity 2023.2.22f1** (MUST BE THIS VERSION!) | Free. Install [Unity Hub](https://unity.com/download) and sign in with a free Unity account. Then open `unityhub://2023.2.22f1/6b19bf4f8115` (or Hub -> Installs -> Install Editor -> Archive). Add the modules **Linux Build Support (IL2CPP)** and **iOS Build Support**. bonkport uses Unity's iOS engine and runtime from your install, and builds a small test project of its own with it. |
| **Build tools**                               | .NET 10 SDK, clang + lld + LLVM tools, glslang, zip, xz.<br>Arch: `sudo pacman -S dotnet-sdk clang lld llvm glslang zip xz`<br>Debian/Ubuntu: `sudo apt install dotnet-sdk-10.0 clang lld llvm glslang-tools zip xz-utils`                                                                                                                                                                      |
| **Apple's iPhoneOS SDK**                      | Comes from Xcode, so it's fetched on a GitHub macOS runner (free GitHub account). See [step 2](#2-get-the-iphoneos-sdk).                                                                                                                                                                                                                                                                        |
| **An iPhone**                                 | 64-bit, iOS 15 or newer. I used an iPhone 15 Pro. Needs about 1 GB free.                                                                                                                                                                                                                                                                                                                        |
| **A way to sideload**                         | [AltStore](https://altstore.io) with a free Apple ID (needs a Windows PC or Mac to run AltServer), or [SideStore](https://sidestore.io). See [Install on your iPhone](#install-on-your-iphone).                                                                                                                                                                                                 |

## Build

### 1. Get the code

```sh
git clone https://github.com/filip-rs/megabonk-ios.git
cd megabonk-ios
```

### 2. Get the iPhoneOS SDK

The SDK is part of Xcode and may not be redistributed, so you fetch a copy once from a **private** repository. The script will
refuse to run in a public one since that would be license violation.

1. Create a new **private** repository on GitHub and add [`.github/workflows/ios-sdk.yml`](.github/workflows/ios-sdk.yml)
   from this repository to it (same path).
2. In that repository, open **Actions -> ios-sdk -> Run workflow**. It takes about 5 minutes.
3. Download the `ios-sdk` artifact from the finished run and put it (the `.zip`, or the files in it) into `work/ios-sdk/`
   here. If you have github-cli: `gh run download -R <you>/<repo> --name ios-sdk --dir work/ios-sdk`.

The build unpacks it. If you have a Mac with Xcode, you can instead copy `$(xcrun --sdk iphoneos --show-sdk-path)` to
`work/ios-sdk/iPhoneOS.sdk`, and `libclang_rt.ios.a` (in Xcode's toolchain, `usr/lib/clang/*/lib/darwin/`) to `work/ios-sdk/`.

### 3. Build the app

```sh
dotnet run -c Release --project src/Bonk.Cli -- build
```

This checks that everything above is in place and tells you what's missing. Then it builds `work/ios/Megabonk.ipa`.
It finds the game in your Steam libraries (you can use `--game <folder>` if it's somewhere else). When the game updates on Steam,
run the same command again.

The app icon is made from the game's Steam artwork (the library capsule and logo, from your Steam client's cache or
Steam's public CDN). To use your own picture, add `--icon <image.png|jpg>`. Many ways to sideload also lets you change the icon.

On a machine with low RAM, add `--jobs 4` to compile fewer files at once.

## Install on your iPhone

The `.ipa` is unsigned. Sign it with whatever tool you use to sideload.

**AltStore (free)**

1. Install AltServer on a Windows PC or Mac and AltStore on your iPhone, following [altstore.io](https://altstore.io)
   (use AltStore Classic).
2. On the iPhone, enable **Settings -> Privacy & Security -> Developer Mode** and restart.
3. Copy `Megabonk.ipa` to the phone (a cable, iCloud, localsend, etc). In AltStore, go to **My Apps -> +** and find the ipa.
4. With a free Apple ID the app expires after 7 days. AltStore refreshes it when your phone and AltServer are on the
   same Wi-Fi, or tap **Refresh All**.

**SideStore** works the same way but refreshes on the phone itself, without a computer, once it's set up. Its setup
also works from Linux: see [sidestore.io](https://sidestore.io).

**Other signers** (a paid developer account, or on-device signing apps with your own certificate) work too. Any tool
that accepts an unsigned `.ipa` will work.

## Playing

- The ipa includes touch controls by default.
- A Bluetooth keyboard works with the game's normal PC keys.
- Saves live in the app. In the Files app, under **On My iPhone -> Megabonk**, you'll also find `player.log`, which I
  really appreciate for bugreports.
- Steam features (achievements, leaderboards, cloud saves) are not available since the whole game runs offline.

## For developers

`dotnet run -c Release --project src/Bonk.Cli -- --help` lists the individual steps (`inspect`, `reference`,
`match-runtime`, `translate`, `ios`, ...) that `build` runs, plus a Linux test mode that runs the translated game on
your PC. [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) explains the design. `dotnet test -c Release` runs the tests.
A pre-commit hook (`git config core.hooksPath tools/git-hooks`) rejects binaries and Unity/IL2CPP files, so game
data can't be committed by accident.

## License

bonkport is licensed under MIT + NO CLAUDE (MITNC-1.0, see [LICENSE](LICENSE)): MIT terms, except Anthropic and anything
operating for it gets no license at all. The vendored decoders keep their own licenses: bcdec (MIT/Unlicense)
and Unity's crunch fork (zlib, see `src/Bonk.Assets/Textures/crunch/LICENSE.txt`). The license covers this tool only.
Megabonk, its code and its assets belong to their owners and are entirely unrelated to this project.
