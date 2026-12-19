# third_party

Fetched at build time, never vendored into git (see .gitignore):

| Project | Use | License |
|---|---|---|
| [SPIRV-Cross](https://github.com/KhronosGroup/SPIRV-Cross) | SPIR-V → MSL | Apache-2.0 |
| [glslang](https://github.com/KhronosGroup/glslang) | GLSL → SPIR-V | BSD-3 / Apache-2.0 |
| [astc-encoder](https://github.com/ARM-software/astc-encoder) | ASTC texture encoding | Apache-2.0 |
| [bcdec](https://github.com/iOrange/bcdec) | BC1–7 decoding (vendored in `src/Bonk.Assets/Textures/`) | MIT / Unlicense |
| [crunch, Unity fork](https://github.com/Unity-Technologies/crunch/tree/unity) | crunched DXT decoding (decoder headers vendored in `src/Bonk.Assets/Textures/crunch/`) | zlib |
| [zsign](https://github.com/zhlynn/zsign) | iOS code signing on Linux | MIT |

NuGet: [Iced](https://github.com/icedland/iced) (MIT), later [AssetsTools.NET](https://github.com/nesrak1/AssetsTools.NET) (MIT).
