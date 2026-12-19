# Architecture

## Repository layout

```
src/Bonk.Cli          command-line front end (bonkport): build, reference, match-runtime, translate, ios, ...
src/Bonk.Elf          ELF64 loader, .eh_frame/.eh_frame_hdr, symbols, PLT/GOT
src/Bonk.Il2Cpp       game install discovery, global-metadata.dat and IL2CPP registration readers
src/Bonk.Assets       Unity serialized files and bundles: shader, texture and Addressables conversion for iOS
src/Bonk.Translator   code survey, runtime matcher, x86-64 → C++ translator (X86/)
runtime/xlat/         header included by translated code: guest CPU state and exact x86 semantics
runtime/              C/C++/ObjC code compiled into the app (bridge, port glue, touch controls, iOS main,
                      loopback + re-host harnesses)
testproj/             our own tiny Unity project: runtime reference builds, reference bundles, iOS export and
                      translator test oracle (no game content)
tests/                xunit tests (C++ fixtures compiled with the host clang at test time)
tools/git-hooks/      pre-commit guard against committing game-derived files (git config core.hooksPath tools/git-hooks)
```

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

## Translator (`bonkport translate`)

Input: every FDE in the `il2cpp` section plus the generated part of `.text` (253k functions, 12.4M
instructions, 188 mnemonics in 576 operand forms: integer, SSE/SSE2, `rep movsq`; no x87, AVX, `lock` or segment
overrides). Output: one C++ function per guest function, `extern "C" void f_<addr>(BonkCpu*)`, sharded 500 per file.

**Model.**
- Registers are C++ locals. `BonkCpu` (guest register file) is only touched at boundaries. On entry the function
  loads the live-in caller-saved registers and `rsp`. Before a call it stores the argument registers written since
  entry or the last call, plus `rsp`. After a call it loads the live result registers.
- Callee-saved registers start at 0: every caller keeps its own copy in its locals, so a callee only ever saves and
  restores them.
- The guest stack is real memory. Calls write the guest return address, so guest backtraces still work.
- Memory accesses are `memcpy`-based loads/stores of host addresses (identity model). RIP-relative operands become
  `BONK_IMG(va)`, defined by the build (loopback: load bias + va; iOS: data-image base + va).
- **Flags.** A flag consumer reached by a single fusible producer (sub/cmp, add, logic/test, inc/dec, neg,
  ucomiss/sd) is computed from that producer's saved operands, so `cmp; jl` becomes `(i64)a < (i64)b`. Otherwise
  the producer materializes only the flags that liveness says a later consumer reads. Variable-count shifts are
  "may-defs" (count 0 leaves flags unchanged).
- **Control flow.** Blocks become labels and `goto`. Clang PIC jump tables are found by a short symbolic
  simulation and turn into a `switch` on the computed target address. Any other indirect jump is a tail call
  through `bonk_jump`. Direct tail calls use `[[clang::musttail]]`. Indirect calls go through `bonk_call`.
- **Exceptions.** A call with an LSDA landing pad is wrapped in `try`, with one `catch` per action in LSDA order
  (`Il2CppExceptionWrapper&`, `...`, cleanup). The handler sets `rax` to a token from `bonk_eh_landing()`, sets
  `rdx` to the selector, and jumps to the guest landing pad. Bridged `__cxa_begin_catch`/`__cxa_end_catch`/
  `_Unwind_Resume` work on that token.
- **Exact semantics** live in `runtime/xlat/bonk_xlat.h`: x86 min/max operand order, cvtt "integer indefinite",
  #DE traps for div/idiv, packed shifts with large counts, and so on. Build flags `-fwrapv -ffp-contract=off
  -fno-math-errno` keep C++ from changing results (for example by fusing a*b+c into an FMA).
- **NaN bit patterns.** C++ does not pin down NaN payloads: the compiler may commute `a+b`, and arm64's default
  NaN is positive where x86's is negative. Float arithmetic results go through `bonk_fix*`. With
  `-DBONK_EXACT_NAN` (`translate --exact-nan`) these reproduce x86 NaNs exactly. Otherwise they are a free bit cast,
  and only code that inspects NaN bit patterns could notice.

**Verification.** `tests/Bonk.Tests/X86DiffTests` generates random snippets from Iced's opcode tables (only the
mnemonics the game uses, random special float/int values, forward branches, division/rep-movsq sequences). Each
snippet is assembled inside a wrapper that loads and stores a `BonkCpu`, translated in test mode, and compiled into
a generated C++ runner. The runner maps the code at a fixed address and runs each case natively and translated
(faults are caught with `sigsetjmp`). It compares all registers, the flags the generator knows are defined (tracked
per path), and memory, bit for bit (the tests build with `BONK_EXACT_NAN`). The same translated C++ is also built as
a freestanding arm64 Linux binary and run under `qemu-aarch64` against the recorded native results, which checks the
arm64 semantics the iPhone will see. Planting a single flag bug makes about 9% of the cases fail.

## IL2CPP code registration (`bonkport registration`)

`s_Il2CppCodegenRegistration` (generated) passes `&g_CodeRegistration`, `&g_MetadataRegistration` and the codegen
options to `il2cpp_codegen_register`. The runtime map names that function, so its caller is found and the constant
arguments are decoded. `CodeRegistration` reads the tables (Unity 2023.2 layout) with relocations applied: per-module
method pointers (indexed by method token), invokers, generic method pointers, generic adjustor thunks (their length
comes from the largest `adjustorThunkIndex` in the generic method table), reverse P/Invoke wrappers,
unresolved-call stubs and interop functions. These are every function the native runtime calls directly, so on iOS
each one needs a native-ABI wrapper whose signature comes from the metadata. For Megabonk that is 247,077 functions,
all of them in the translate set.

## Linux loopback (`bonkport loopback`)

`libbonk_loopback.so` (LD_PRELOAD) runs the translation inside the real Linux player, so the translator can be
validated on a PC.

- It interposes `dlopen`. When the player loads GameAssembly.so, it patches the entry of every translated function
  (5 bytes or longer) with `jmp rel32` to a stub near the image: `movabs r11, f_<addr>; movabs r10, bonk_entry; jmp r10`.
- **Native → translated (`bonk_entry`).** Saves the argument registers. Puts a guest frame below the thread's current
  guest top and copies 16 stack-argument qwords. Runs the translation, then returns rax/rdx/xmm0/xmm1.
- **Translated → native (`bonk_bridge` → `bonk_native_call`).** Lowers the thread's guest top (so callbacks nest
  below), copies 16 stack-argument qwords from the guest stack onto the native stack, loads the argument registers,
  and calls the original code. Runtime functions and imports are bridged this way. The C++ exception ABI
  (`__cxa_begin_catch` and friends) goes to `runtime/bridge/bonk_eh.cpp` instead.
- **Indirect calls/jumps (`bonk_call`/`bonk_jump`).** Look up the original address in the generated table, and
  otherwise run it natively (checked to be executable code).
- **Guest stacks.** Per thread, 8 MB. Each thread starts on plain memory and switches to `il2cpp_gc_alloc_fixed`
  memory (scanned by the GC) at its first outermost entry once the GC is running.
- Both boundary functions have normal frames with CFI, so C++ exceptions cross them in either direction.
- Environment: `BONK_LB_DISABLE`, `BONK_LB_ONLY`/`BONK_LB_SKIP` (address files), `BONK_LB_RANGE` (bisect by table
  index), `BONK_LB_STACK` (MB), `BONK_LB_VERBOSE`.

Result on `testproj` (86,752 functions, 80,887 patched): all 35 feature tests (exceptions, async, threads,
reflection, regex, JSON, GC, interop, Unity objects, coroutines, ...) print output identical to the native player.
Megabonk runs and plays in loopback (M1).

**Census (`BONK_LB_CENSUS=<file>`, `runtime/bridge/bonk_census.h`).** Records every crossing between native and
translated code as (kind, callee, caller, count). On `testproj`:
- native → translated: only invokers, called from `Runtime::InvokeWithThrow`, plus the codegen registration callback;
- translated → native: runtime helpers (direct calls by mangled name) and Unity engine bindings (indirect calls to
  resolved internal calls).

## Re-host on Linux (`bonkport rehost`)

This is the iOS architecture, run on the PC. It builds a replacement `GameAssembly.so` for the game's own Linux player
in `work/rehost/player`. Executables are copied and data folders are linked, so the install is never modified. It has
four parts:

1. **Native runtime.** libil2cpp, Boehm GC, zlib and brotli are compiled from the Unity installation's sources
   (`Editor/Data/il2cpp`), with the defines Unity's own player build uses (read from the Bee build graph of a
   `testproj` IL2CPP build), and linked with Unity's prebuilt `baselib.a`. On iOS this becomes the same sources with
   `--target=arm64-apple-ios`.
2. **Translated code.** The same objects that loopback uses.
3. **Data image (`bonk-image.bin`, `DataImage.cs`).** Every non-code allocated section of the game's GameAssembly.so
   (.rodata, .data.rel.ro, .got, .data, .bss, ...) at its original offset, plus a list of the 450k slots holding
   image-relative pointers. `runtime/rehost/bonk_rehost.cpp` reserves the original address range, maps only the data,
   and adds the base to those slots. Code pointers stay guest addresses, and translated code calls them through
   `Dispatch`.
4. **Glue.** The runtime calls `g_CodegenRegistration` during `il2cpp_init`. Ours loads the image and passes the
   image's own `g_CodeRegistration`/`g_MetadataRegistration` to `il2cpp_codegen_register`.

The boundary is small. In libil2cpp, the only function pointers taken from generated data that the native runtime
**calls** have fixed C signatures:
- invokers;
- module initializers;
- P/Invoke marshal to/from native and cleanup;
- CCW factories;
- reverse P/Invoke wrappers (11 in the game).

The loader overwrites those slots (21k in the game) with native entry stubs. Everything else (method pointers,
generic methods, adjustor thunks, delegate wrappers) is only called by generated code, or passed to an invoker.

**Shared runtime state.** Generated code reads exactly one mutable runtime global, `il2cpp_defaults`, through one
GOT slot (in both `testproj` and the game; 17k sites in the game, in inlined marshaling helpers).
`SharedDataResolver.cs` finds such slots: they are GOT slots that generated code reads, whose target is writable data
that runtime code also references. It names them by decoding the matched function in the full-symbol reference build
at the same instruction index; for `il2cpp_defaults` that was 304 of 304 votes. The loader points the slot at the
native runtime's copy.

**Runtime function names must be exact here.** Loopback runs the original bytes, so a wrong name was harmless. The
re-host calls the native function **by name**. A function whose body is `IL2CPP_UNREACHABLE` compiles to nothing, so
its symbol aliases the next function: `ThreadPool.ReportThreadStatus` had the same address as `RequestWorkerThread`.
The matcher now prefers the symbol that has a size. That fixed five names, three of them real misnamings, including
the one that kept thread-pool workers from starting.

Result on `testproj`: all 37 test lines identical to the native player. The game builds (253k functions, 505 runtime
bridges, all resolved) and boots through the loading scene to the same point as the original player in a headless,
Steam-less sandbox. That point is where the original itself fails in that setup.

### Typed crossings (the iOS boundary)

Inside translated code the x86-64 System V convention holds. Native code on iOS uses AAPCS64, so every crossing
needs the real C signature. `runtime/bridge/bonk_abi.h` reads System V arguments from the guest registers and stack
and makes an ordinary typed C++ call, so the compiler applies the native convention. Entries work the same way in
reverse. All signatures come from declarations or metadata, never from guesses:

| Crossing | Count (game) | Typed from |
|---|---|---|
| Runtime functions called directly | 441 | Demangled name, called by name in a TU that includes all libil2cpp headers. C++ overload resolution picks the declaration, and constructors and destructors become placement-new and explicit destructor calls (`BridgeGenerator.cs`) |
| Imports: libm, memcpy, PAL (`SystemNative_*`, zlib) | 64 | Fixed C types for libc; declarations harvested from libil2cpp's `.cpp` files for the PAL |
| Internal calls (engine bindings) | 1,513 | The name passed to `il2cpp_codegen_resolve_icall` → the metadata method → `RuntimeTypes` (the binary's `Il2CppType` table) → C function type. The resolve bridge registers native pointer → `bonk::Indirect<sig>` (`IcallThunks.cs`) |
| libil2cpp stubs and invokers stored in `MethodInfo` (array invokers, fully-shared-generic redirects, missing/ambiguous/too-deep stubs) | 11 | Public getters, or a wrapper that compiles `GenericMethod.cpp` unmodified plus accessors for its file-local stubs (`runtime/il2cpp-overrides`) |
| Invokers, module initializers, marshaling functions (entries) | 21k slots | Fixed signatures (`bonk::InvokerEntry<f_x>` and friends) |
| P/Invokes into desktop libraries (Steam, libudev, SDL2) | — | On iOS, stubs that return 0 (`bonk_pinvoke.cpp`); real libraries on Linux unless `BONK_IOS_SHIMS=1` |

`BONK_STRICT=1` makes any crossing without a typed bridge fatal, with a diagnostic, so the Linux re-host finds what
the iOS build could not call. Results:
- `testproj`: strict, all 37 lines identical to native.
- The game: strict with iOS shims on a virtual X display reaches the title screen and its first-run dialog.

`tools/run-rehost.sh --ios` runs a whole session this way, in a separate home folder.

## iOS app (`bonkport ios`)

The same pipeline as the re-host (`PortBuild.cs`) for `arm64-apple-ios15.0`, cross-compiled with the system clang and
linked by ld64.lld against the iPhoneOS SDK. The SDK and clang's iOS runtime library come from the `ios-sdk` workflow
on a GitHub macOS runner, which never sees game files. The pieces:

- **IL2CPP runtime:** libil2cpp, Boehm GC, zlib and brotli for iOS, from the same sources and defines. libil2cpp
  detects iOS from `TargetConditionals.h`, and baselib comes from iOS Build Support.
- **Translated code:** the same shards, compiled for arm64.
- **Glue:** typed only. There is no System V passthrough on arm64, so `bonk_port.cpp` compiles it out and a missing
  bridge stops with a diagnostic. Reverse P/Invoke wrappers get typed entries from their metadata signatures.
- **Unity player:** `libiPhone-lib-il2cpp.a` from the user's Unity install, plus the Trampoline sources as configured
  by an iOS export of `testproj` (Unity exports Xcode projects on Linux). The registration functions are generated
  from the library's symbols: 69 engine modules and 9,462 internal calls. Xcode builds the player as
  UnityFramework.framework; here it is linked statically, and `runtime/ios/bonk_main.mm` creates the UnityFramework
  object directly. It also copies stdout/stderr to `Documents/player.log`, readable in the Files app.
- **Bundle:** the exported Info.plist with names filled in, `UILaunchScreen` instead of storyboards (which would need
  `ibtool`), the data image, and a Data folder.
- **Icon (`AppIcon.cs`):** loose PNGs named by `CFBundleIcons` (an asset catalog would need `actool`). The picture is
  `--icon <image>`, or else made from the game's Steam artwork (library capsule, center square, with the logo on top)
  from the Steam client's cache or Steam's public CDN, or else the game's window icon. No artwork is in the repository.
- **`bonkport build`** checks the prerequisites, unpacks the SDK download, and runs reference → match-runtime →
  translate → ios. A stamp of the game's code and metadata (`work/build-stamp.txt`) tells it when a game update needs
  the game-specific steps again.

Platform type spellings differ. The reference build's demangled names are x86-64 Linux ones, where `long` is both
`int64_t` and `intptr_t`; on iOS `int64_t` is `long long`. Bridges therefore pass pointers whose spelling came from
`long` as `bonk::AnyPtr`, which converts to the declared pointer type, and keep every other pointer exact for
overload resolution.

## Asset retargeting

- Patch the target platform in every serialized file and Addressables bundle.
- Addressables: retargeting rewrites the bundles, so the CRCs in the content catalog no longer match and Unity
  refuses to load them ("CRC Mismatch"; for Megabonk that is every localization table). The catalog's CRCs are set
  to 0 ("don't check") in place (`AddressablesCatalog.cs`).
- Shaders: the Linux build's Vulkan SPIR-V (or, for OpenGL-only shaders, its GLSL via glslang) goes through
  SPIRV-Cross to MSL and is written in Unity's Metal sub-program format (learned from reference builds of `testproj`).
- Textures (Texture2D and Cubemap): decode BC1/3/7, then encode ASTC with astcenc. Crunched DXT (Unity's crunch fork,
  vendored decoder in `Textures/crunch/`) is unpacked to DXT first. Left as DXT, iOS decrunches and decompresses on the
  device, and for cubemaps (skyboxes) that comes out as vertical stripes.
- Built-in resources: swapped for the iOS versions from the user's Unity install, with every referenced PathID checked.

## Touch controls

`runtime/touch/`: a UIKit overlay on top of Unity's view, and a virtual keyboard at the engine's input icalls.

- **Virtual keyboard (`bonk_input.cpp`).** The `il2cpp_codegen_resolve_icall` bridge passes every resolved internal
  call through `bonk_input_hook`, which swaps in wrappers (same signature) for `Input.GetKeyInt/GetKeyDownInt/
  GetKeyUpInt/anyKey`. A wrapper ORs the virtual keys into the engine's answer, so the game's input layer sees
  ordinary key presses and its own bindings apply. Virtual key state is sampled once per frame (`Time.frameCount`),
  which gives GetKeyDown/Up one-frame edges and makes a tap shorter than a frame still count.
- **When to show it.** The `Cursor.lockState`/`Cursor.visible` setters are wrapped too: locked or hidden cursor
  means mouse-look gameplay. Only then does the overlay show and claim touches; otherwise every touch goes to Unity,
  where touches act as the mouse (menus, level-up choices).
- **Overlay (`bonk_touch.mm`).** A floating joystick on the left half presses WASD (eight directions), and buttons on
  the right press Space (jump), Left Ctrl (slide), E (interact), Escape (pause) and Tab (map, held): the common PC
  defaults. Touches
  elsewhere fall through to Unity's view, so dragging on the right turns the camera as the mouse. Unity's view is made
  non-exclusive so the joystick and a camera drag work at the same time.
- **Frame rate.** `Application.targetFrameRate = -1` means "as fast as vsync allows" on desktop but 30 fps on iOS; the
  setter maps it to 60 there, and 60 is set at start in case the game never sets it.

Testing on the PC re-host: `BONK_INPUT_TEST_HOLD=<KeyCode>` holds a virtual key during gameplay,
`BONK_INPUT_TEST_FOCUS=1` reports the app as focused (Xvfb without a window manager never gives it focus, and the
input layer ignores keys then), `BONK_INPUT_LOG`, `BONK_INPUT_LOG_QUERIES` and `BONK_INPUT_LOG_ICALLS` log state
changes, the keys the game polls, and every resolved internal call.
