# Architecture

## Why static translation

An IL2CPP player build ships C# code only as native machine code (`GameAssembly.so`/`.dll`) plus
`global-metadata.dat` (names, signatures, layouts — no method bodies). Megabonk exists only as x86-64 builds,
so there is no IL to feed into Unity's iOS IL2CPP pipeline and no ARM code to reuse. The options are:

| Option | Verdict |
|---|---|
| Decompile to C# and rebuild in Unity | Not automatable (Cpp2IL can't emit compilable C#); manual RE would put game code in the repo. |
| Emulate x86 on the phone | iOS forbids JIT; an interpreter is far too slow for this game. |
| **Statically translate x86-64 → C++ → ARM64** | Fully automatic, reproducible from the user's own files. Chosen. |

## Pipeline

```
install ──► inspect/validate
   ├─ GameAssembly.so ─► ELF + IL2CPP model ─► translator (x86-64 → C++) ─┐
   ├─ global-metadata.dat (shipped unchanged) ─────────────────────────────┤
   │   Unity <same version> + iOS Build Support (user-installed):          ├─► clang / ld64.lld (arm64-apple-ios)
   │     libiPhone-lib.a, Trampoline, libil2cpp source ────────────────────┘     + runtime/ (bridge, shims, touch)
   ├─ serialized files / bundles ─► retargeter (platform, GLSL→MSL, BC→ASTC) ─► .app ─► sign ─► .ipa
```

## Key decisions

1. **Translate only managed code.** The managed code is in its own ELF section (`il2cpp`). The libil2cpp runtime
   (`.text`, with symbols) is *not* translated. It's replaced by the native iOS libil2cpp built from the matching
   Unity version's source. The engine is Unity's own iOS static library.
2. **Identity memory model.** Guest pointers are host pointers. The original data sections are loaded as one
   image and relocated with `.rela.dyn`. Code pointers in data are swapped for native wrappers of the translated
   functions, and original code addresses only survive as constants resolved through a lookup table.
3. **ABI boundary derived from metadata.** Translated code calls translated code with a guest-CPU context
   (x86-64 SysV convention, register state kept in locals). Every crossing to or from native code goes through
   generated thunks whose signatures come from:
   - runtime callees: matched to the same libil2cpp function in the iOS build (see "Naming runtime functions");
   - icalls: the icall name string, which embeds the parameter types;
   - managed methods called by the runtime (method pointers, invokers): IL2CPP metadata.
4. **Exceptions.** Each function's LSDA (`.gcc_except_table`) gives try ranges and landing pads. Translated call
   sites inside a try range are wrapped in C++ `try/catch`, and `__cxa_begin_catch`/`__cxa_end_catch`/`_Unwind_Resume`
   are bridged.
5. **GC.** Guest stacks live in host memory. Their active ranges and saved register contexts are pushed as roots
   (Boehm `GC_set_push_other_roots`).
6. **Memory ordering.** `lock`-prefixed ops and `xchg mem` become seq_cst atomics, and `mfence` becomes a fence. A
   `--tso` mode (acquire/release on every access) is available if a race ever shows up.
7. **Loopback first.** The same generated C++ compiles for x86-64 Linux and can be injected into the real game
   (LD_PRELOAD, swapping method pointers), with per-function toggles. That gives bisectable, on-PC validation of
   the translator before any device work.
8. **Nothing game-specific in the repo.** Every address, table and name the pipeline needs is discovered from
   the install at build time. Hooks (touch input, platform shims) target Unity-level APIs where possible.

## Naming runtime functions (`bonkport reference` + `match-runtime`)

A shipped player keeps the generated code and the libil2cpp runtime in one `.so`. Unity stores their symbols in a
separate `GameAssembly.debug` that never ships. Only exported `il2cpp_*` API and some C++ library symbols remain.

libil2cpp does not depend on the game, so we build our own reference instead. `bonkport reference` builds `testproj`
(our own content) as a Linux IL2CPP player with the game's Unity version and Unity's own toolchain (clang/LLD 9.0.1 +
Buildroot sysroot packages), keeping its `GameAssembly.debug`. It then relinks the same objects with Unity's LLD,
but with `--whole-archive` and without `--gc-sections`, so the reference also contains runtime functions
`testproj` never calls (for example icall implementations).

`match-runtime` names the game's functions against both references:

1. **Exact:** position-independent fingerprints (branch targets and RIP-relative displacements masked, plus tokens
   for referenced strings/GOT symbols) that are unique on both sides.
2. **Context:** fingerprint plus the names of already-identified callees, which separates byte-identical thunks.
3. **Propagation:** the k-th callee of a matched pair matches the k-th callee of its partner.
4. **Alignment:** the linker keeps each object file's functions in order, so unmatched functions between two matched
   neighbours are aligned (LCS) with the reference functions between the corresponding neighbours.
5. **Equivalence:** byte-identical wrappers calling the same named functions may take any equivalent name. Leaf
   functions are excluded.

The reference's DWARF compile units tell generated code (`il2cppOutput/*.cpp`, template/inline instances) apart
from runtime code (libil2cpp lumps, prebuilt libs). The linker places all generated objects first, so `.text` splits
at one boundary:

- **Below the boundary: generated code → translated** (together with the `il2cpp` section).
- **Above it: runtime → bridged** to the same-named function in the native iOS libil2cpp (mangled C++ names are
  identical under the Itanium ABI).

The build fails if translated code calls any runtime function that is still unnamed ("BLOCKERS").

## Asset retargeting

- Patch the target platform in every serialized file and Addressables bundle.
- Shaders: the Linux build ships GLSL, which goes glslang → SPIR-V → SPIRV-Cross → MSL and is written in Unity's
  Metal sub-program format (learned from reference builds of `testproj`).
- Textures: decode BC1–7, then encode ASTC with astcenc.
- Built-in resources: swapped for the iOS versions from the user's Unity install, with every referenced PathID checked.

## Touch controls

A native UIKit overlay (joystick, camera drag, action buttons) appears while the cursor is locked (gameplay).
Otherwise touches act as the mouse. Input is injected as a virtual keyboard + mouse at the Unity input icall layer,
so the game's default bindings work unchanged.
