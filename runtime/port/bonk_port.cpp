// bonk_port.cpp: runs translated code on a natively compiled IL2CPP runtime. Shared by the iOS build and the Linux
// re-host (the same architecture exercised on x86-64, where the player and native ABI match the original's).
//
// The program contains:
//   - libil2cpp, Boehm GC, zlib and brotli compiled from the Unity installation's sources (native code);
//   - the translated generated code (f_<va> functions), which keeps the x86-64 guest state in a BonkCpu;
//   - the data image (bonk-image.bin, made from the game's GameAssembly.so at build time): the original data
//     sections at their original offsets, relocated to wherever they are mapped. Code pointers in it stay guest
//     addresses; translated code calls them through Dispatch. The few slots the native runtime calls (invokers,
//     module initializers, marshaling functions, reverse P/Invoke wrappers) are replaced with native entries.
// The runtime calls g_CodegenRegistration during il2cpp_init; it loads the image and registers its code and
// metadata tables with the native runtime.
//
// Crossings are typed (bridge/bonk_abi.h: runtime functions, imports, internal calls, the fixed-signature entries).
// On x86-64 a call to native code without a known signature can fall back to a System V passthrough; BONK_STRICT=1
// turns that into an error, which is what happens on every other architecture.
//
// Environment: BONK_IMAGE=<path> (default: bonk-image.bin next to the executable/library), BONK_LB_STACK=<MB>,
// BONK_LB_VERBOSE=1, BONK_LB_CENSUS=<file> (see bridge/bonk_census.h), BONK_STRICT=1.
#include "xlat/bonk_xlat.h"
#include <dlfcn.h>
#include <pthread.h>
#include <sys/mman.h>
#include <unistd.h>
#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

extern "C" u64 bonk_image_base = 0;
extern "C" u64 bonk_image_size = 0;

struct BonkFnEntry
{
    u64 va;
    u64 size;
    BonkFn fn;
};
struct BonkSlotPatch
{
    u64 va;    // slot in the image
    u64 value; // native address to store there
};
struct BonkWrapper
{
    u64 native; // native entry stub
    u64 va;     // translated function it enters
};
extern "C" const BonkFnEntry bonk_fn_table[]; // generated, sorted by va
extern "C" const u64 bonk_fn_count;
extern "C" const BonkSlotPatch bonk_slot_patches[];
extern "C" const u64 bonk_slot_patch_count;
extern "C" const BonkWrapper bonk_wrappers[];
extern "C" const u64 bonk_wrapper_count;
extern "C" const u64 bonk_registration[3]; // image offsets of g_CodeRegistration, g_MetadataRegistration, codegen options

#if defined(__x86_64__)
#define BONK_SYSV_PASSTHROUGH 1
extern "C" void bonk_native_call(BonkCpu* cpu, u64 target);
#else
#define BONK_SYSV_PASSTHROUGH 0
#endif
#ifndef MAP_NORESERVE
#define MAP_NORESERVE 0
#endif
typedef void (*BonkThunk)(BonkCpu* cpu, u64 fn); // typed bridge for calls through a native function pointer
extern "C" void* il2cpp_gc_alloc_fixed(size_t size);
extern "C" size_t il2cpp_gc_get_heap_size();

namespace
{
long ThreadId()
{
#if defined(__APPLE__)
    u64 id = 0;
    pthread_threadid_np(nullptr, &id);
    return (long)id;
#else
    return ThreadId();
#endif
}

bool g_verbose = false;
bool g_strict = false;
u64 g_stackSize = 8ull << 20;

void Log(const char* fmt, ...) __attribute__((format(printf, 1, 2)));
void Log(const char* fmt, ...)
{
    if (!g_verbose) return;
    va_list ap;
    va_start(ap, fmt);
    std::fprintf(stderr, "[bonk] ");
    std::vfprintf(stderr, fmt, ap);
    std::fprintf(stderr, "\n");
    va_end(ap);
}

[[noreturn]] void Fatal(const char* fmt, ...) __attribute__((format(printf, 1, 2)));
[[noreturn]] void Fatal(const char* fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    std::fprintf(stderr, "bonk: ");
    std::vfprintf(stderr, fmt, ap);
    std::fprintf(stderr, "\n");
    va_end(ap);
    std::abort();
}

// ---------------------------------------------------------------------------------------------------------------
// Guest threads and stacks
// ---------------------------------------------------------------------------------------------------------------
struct Thread
{
    alignas(64) BonkCpu cpu;
    u64 guestLo = 0, guestHi = 0;
    u64 guestTop = 0;     // where a new (nested) guest frame starts
    bool scanned = false; // guest stack is GC memory (scanned for roots)
};
thread_local Thread* t_thread = nullptr;

void SetStack(Thread& t, void* stack, bool scanned)
{
    t.guestLo = (u64)stack;
    t.guestHi = ((u64)stack + g_stackSize - 256) & ~15ull;
    t.guestTop = t.guestHi;
    t.scanned = scanned;
}

/// Guest stacks come from the GC (so object pointers spilled there are roots) once the GC is running. Before that a
/// thread gets plain memory and switches at its next outermost entry, when no guest frames are live.
void EnsureScannedStack(Thread& t)
{
    if (t.scanned || t.guestTop != t.guestHi || il2cpp_gc_get_heap_size() == 0) return;
    void* stack = il2cpp_gc_alloc_fixed(g_stackSize);
    if (!stack) return;
    void* old = (void*)t.guestLo;
    SetStack(t, stack, true);
    if (old) munmap(old, g_stackSize);
    Log("thread %ld: guest stack %p is GC-scanned", ThreadId(), stack);
}

Thread& CurrentThread()
{
    if (t_thread) return *t_thread;
    auto* t = new Thread();
    std::memset(&t->cpu, 0, sizeof t->cpu);
    void* stack = mmap(nullptr, g_stackSize, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (stack == MAP_FAILED) Fatal("cannot allocate a guest stack");
    SetStack(*t, stack, false);
    t_thread = t;
    Log("thread %ld: guest stack %p (%llu MB)", ThreadId(), stack, (unsigned long long)(g_stackSize >> 20));
    return *t;
}

const BonkFnEntry* Find(u64 va)
{
    const BonkFnEntry* end = bonk_fn_table + bonk_fn_count;
    const BonkFnEntry* e = std::lower_bound(bonk_fn_table, end, va, [](const BonkFnEntry& x, u64 v) { return x.va < v; });
    return e != end && e->va == va ? e : nullptr;
}

std::vector<BonkWrapper> g_wrappers; // sorted by native address

const BonkFnEntry* FindWrapper(u64 native)
{
    auto it = std::lower_bound(g_wrappers.begin(), g_wrappers.end(), native, [](const BonkWrapper& w, u64 v) { return w.native < v; });
    return it != g_wrappers.end() && it->native == native ? Find(it->va) : nullptr;
}

#if BONK_SYSV_PASSTHROUGH
struct SaveArea
{
    u64 rdi, rsi, rdx, rcx, r8, r9, rax, r11;
    u32x4 xmm[8];
};
static_assert(sizeof(SaveArea) == 192, "matches bonk_lb_asm.S");
#endif
} // namespace

#include "bridge/bonk_census.h"

// ---------------------------------------------------------------------------------------------------------------
// Data image
// ---------------------------------------------------------------------------------------------------------------
namespace
{
struct ImageHeader
{
    char magic[8];
    u64 vaEnd;
    u32 sectionCount, relocCount;
    u64 dataOffset;
};
struct ImageSection
{
    u64 va, size, fileOffset;
    u32 flags, reserved;
};

std::string ImagePath()
{
    if (const char* p = std::getenv("BONK_IMAGE")) return p;
    Dl_info self{};
    dladdr((void*)&ImagePath, &self);
    std::string dir = self.dli_fname ? self.dli_fname : ".";
    size_t slash = dir.rfind('/');
    dir = slash == std::string::npos ? "." : dir.substr(0, slash);
    return dir + "/bonk-image.bin";
}

void LoadImage()
{
    if (bonk_image_base) return;
    std::string path = ImagePath();
    FILE* f = std::fopen(path.c_str(), "rb");
    if (!f) Fatal("cannot open the data image %s", path.c_str());
    std::fseek(f, 0, SEEK_END);
    long fileSize = std::ftell(f);
    std::fseek(f, 0, SEEK_SET);
    std::vector<u8> file((size_t)fileSize);
    if (std::fread(file.data(), 1, file.size(), f) != file.size()) Fatal("cannot read %s", path.c_str());
    std::fclose(f);

    ImageHeader h;
    std::memcpy(&h, file.data(), sizeof h);
    if (std::memcmp(h.magic, "BONKIMG1", 8) != 0) Fatal("%s is not a bonk data image", path.c_str());
    auto* sections = (const ImageSection*)(file.data() + sizeof h);
    auto* relocs = (const u32*)(sections + h.sectionCount);

    // Reserve the whole original address range; only the data sections become accessible.
    u8* base = (u8*)mmap(nullptr, h.vaEnd, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
    if (base == MAP_FAILED) Fatal("cannot reserve %llu bytes for the data image", (unsigned long long)h.vaEnd);
    long page = sysconf(_SC_PAGESIZE);
    for (u32 i = 0; i < h.sectionCount; i++)
    {
        const ImageSection& s = sections[i];
        u64 lo = s.va & ~(u64)(page - 1), hi = (s.va + s.size + page - 1) & ~(u64)(page - 1);
        if (mprotect(base + lo, hi - lo, PROT_READ | PROT_WRITE) != 0) Fatal("mprotect image section at 0x%llx", (unsigned long long)s.va);
        if (s.fileOffset) std::memcpy(base + s.va, file.data() + s.fileOffset, s.size);
    }
    for (u32 i = 0; i < h.relocCount; i++) *(u64*)(base + relocs[i]) += (u64)base;
    for (u64 i = 0; i < bonk_slot_patch_count; i++) *(u64*)(base + bonk_slot_patches[i].va) = bonk_slot_patches[i].value;

    g_wrappers.assign(bonk_wrappers, bonk_wrappers + bonk_wrapper_count);
    std::sort(g_wrappers.begin(), g_wrappers.end(), [](const BonkWrapper& a, const BonkWrapper& b) { return a.native < b.native; });

    bonk_image_size = h.vaEnd;
    bonk_image_base = (u64)base;
    std::fprintf(stderr, "[bonk] data image %s at %p: %u sections, %u relocations, %llu native slots; %llu translated functions\n",
                 path.c_str(), (void*)base, h.sectionCount, h.relocCount, (unsigned long long)bonk_slot_patch_count,
                 (unsigned long long)bonk_fn_count);
}
} // namespace

// libil2cpp's codegen registration entry point (normally defined by the generated Il2CppCodeRegistration.cpp).
struct Il2CppCodeRegistration;
struct Il2CppMetadataRegistration;
struct Il2CppCodeGenOptions;
void il2cpp_codegen_register(const Il2CppCodeRegistration* const codeRegistration,
                             const Il2CppMetadataRegistration* const metadataRegistration,
                             const Il2CppCodeGenOptions* const codeGenOptions);
typedef void (*CodegenRegistrationFunction)();

extern "C" void bonk_register_runtime_natives(); // bonk_runtime_natives.cpp
extern "C" __attribute__((weak)) void bonk_platform_started(); // optional: the platform's main (iOS crash diagnostics)

static void BonkCodegenRegistration()
{
    LoadImage();
    bonk_register_runtime_natives();
    if (bonk_platform_started) bonk_platform_started(); // after the engine's own startup, before managed code runs
    il2cpp_codegen_register((const Il2CppCodeRegistration*)(bonk_image_base + bonk_registration[0]),
                            (const Il2CppMetadataRegistration*)(bonk_image_base + bonk_registration[1]),
                            (const Il2CppCodeGenOptions*)(bonk_image_base + bonk_registration[2]));
}
CodegenRegistrationFunction g_CodegenRegistration = BonkCodegenRegistration;

// libil2cpp records the bounds of the "il2cpp" code section to tell managed frames from native ones in stack traces.
// Translated code is ordinary native code here, so the range is empty.
char __start_il2cpp = 0;
char __stop_il2cpp = 0;

// ---------------------------------------------------------------------------------------------------------------
// Frames for typed crossings (bridge/bonk_abi.h)
// ---------------------------------------------------------------------------------------------------------------
extern "C" u64 bonk_native_enter(BonkCpu* cpu)
{
    Thread& t = CurrentThread();
    u64 saved = t.guestTop;
    // A translated function the native callee calls back into gets its guest frame below ours.
    t.guestTop = (cpu->gpr[4] - 128) & ~15ull;
    return saved;
}

extern "C" void bonk_native_leave(u64 saved)
{
    t_thread->guestTop = saved;
}

extern "C" BonkCpu* bonk_guest_enter(u64* saved)
{
    Thread& t = CurrentThread();
    EnsureScannedStack(t);
    u64 rsp = ((t.guestTop - 16 * 8) & ~15ull) - 8; // rsp % 16 == 8 at function entry, like after a call
    if (rsp < t.guestLo + 4096) Fatal("guest stack overflow");
    st64(rsp, 0); // guest return address: none (returns to native code)
    *saved = t.guestTop;
    t.guestTop = rsp - 128;
    t.cpu.gpr[4] = rsp;
    return &t.cpu;
}

extern "C" void bonk_guest_leave(u64 saved)
{
    t_thread->guestTop = saved;
}

// ---------------------------------------------------------------------------------------------------------------
// Translated → native
// ---------------------------------------------------------------------------------------------------------------
#if BONK_SYSV_PASSTHROUGH
/// System V passthrough to native code of unknown signature (x86-64 only).
static void Bridge(BonkCpu* cpu, u64 target)
{
    u64 saved = bonk_native_enter(cpu);
    struct Restore { u64 saved; ~Restore() { bonk_native_leave(saved); } } restore{saved};
    bonk_native_call(cpu, target);
}
#endif

static void Untyped(BonkCpu* cpu, u64 target, const char* what, void* caller = nullptr)
{
    if (g_strict || !BONK_SYSV_PASSTHROUGH)
    {
        Dl_info di{}, ci{};
        dladdr((void*)target, &di);
        if (caller) dladdr(caller, &ci);
        Fatal("%s to native %p (%s+0x%llx %s) has no typed bridge; caller %s+0x%llx %s, guest rsp %p", what, (void*)target,
              di.dli_fname ? di.dli_fname : "?", (unsigned long long)(target - (u64)di.dli_fbase), di.dli_sname ? di.dli_sname : "",
              ci.dli_fname ? ci.dli_fname : "?", (unsigned long long)((u64)caller - (u64)ci.dli_fbase), ci.dli_sname ? ci.dli_sname : "",
              (void*)cpu->gpr[4]);
    }
#if BONK_SYSV_PASSTHROUGH
    Bridge(cpu, target);
#endif
}

extern "C" void bonk_bridge(BonkCpu* cpu, u64 target)
{
    census::Record(census::Direct, target, (u64)__builtin_return_address(0));
    Untyped(cpu, target, "direct call");
}

// Native functions translated code reaches through pointers (resolved internal calls, ...), with their typed bridge.
namespace
{
struct NativeThunkSlot
{
    std::atomic<u64> fn{0};
    std::atomic<BonkThunk> thunk{nullptr};
};
constexpr u64 kThunkSlots = 1ull << 16;
NativeThunkSlot g_thunks[kThunkSlots];

BonkThunk FindThunk(u64 fn)
{
    for (u64 i = (fn >> 4) * 0x9E3779B97F4A7C15ull >> 48, n = 0; n < kThunkSlots; i = (i + 1) & (kThunkSlots - 1), n++)
    {
        u64 cur = g_thunks[i].fn.load(std::memory_order_acquire);
        if (cur == fn) return g_thunks[i].thunk.load(std::memory_order_acquire);
        if (cur == 0) return nullptr;
    }
    return nullptr;
}
} // namespace

struct BonkIcallThunk
{
    const char* name;
    BonkThunk thunk;
};
extern "C" const BonkIcallThunk bonk_icall_thunks[]; // generated, sorted by name
extern "C" const u64 bonk_icall_thunk_count;
extern "C" void bonk_register_native(u64 fn, BonkThunk thunk);

extern "C" u64 bonk_input_hook(const char* name, u64 fn); // runtime/touch/bonk_input.cpp

/// Called by the il2cpp_codegen_resolve_icall bridge with the name and the native function it resolved to. Returns the
/// function translated code gets: the same one, or a wrapper with the same signature (touch controls).
extern "C" u64 bonk_after_resolve_icall(const char* name, u64 fn)
{
    if (!fn || !name) return fn;
    fn = bonk_input_hook(name, fn);
    const BonkIcallThunk* end = bonk_icall_thunks + bonk_icall_thunk_count;
    const BonkIcallThunk* it = std::lower_bound(bonk_icall_thunks, end, name,
                                                [](const BonkIcallThunk& t, const char* n) { return std::strcmp(t.name, n) < 0; });
    if (it != end && std::strcmp(it->name, name) == 0) bonk_register_native(fn, it->thunk);
    else Log("internal call %s has no typed bridge", name);
    return fn;
}

extern "C" void bonk_register_native(u64 fn, BonkThunk thunk)
{
    if (!fn || !thunk) return;
    for (u64 i = (fn >> 4) * 0x9E3779B97F4A7C15ull >> 48, n = 0; n < kThunkSlots; i = (i + 1) & (kThunkSlots - 1), n++)
    {
        u64 cur = 0;
        if (g_thunks[i].fn.load(std::memory_order_acquire) == fn) { g_thunks[i].thunk.store(thunk, std::memory_order_release); return; }
        // Publish the thunk before the key so a reader that sees the key also sees the thunk.
        if (g_thunks[i].fn.load(std::memory_order_relaxed) == 0)
        {
            g_thunks[i].thunk.store(thunk, std::memory_order_release);
            if (g_thunks[i].fn.compare_exchange_strong(cur, fn, std::memory_order_acq_rel)) return;
            if (cur == fn) { g_thunks[i].thunk.store(thunk, std::memory_order_release); return; }
        }
    }
    Fatal("native thunk table full");
}

extern "C" [[noreturn]] void bonk_missing(BonkCpu* cpu, const char* name)
{
    Fatal("translated code called runtime function %s, which the native runtime does not provide (guest rsp %p)", name,
          (void*)cpu->gpr[4]);
}

static inline void Dispatch(BonkCpu* cpu, u64 target, void* caller, census::Kind kind)
{
    if (target - bonk_image_base < bonk_image_size)
    {
        if (const BonkFnEntry* e = Find(target - bonk_image_base))
        {
            e->fn(cpu);
            return;
        }
        Fatal("%s from %p to image offset 0x%llx, which is not a translated function", kind == census::Call ? "call" : "jump",
              caller, (unsigned long long)(target - bonk_image_base));
    }
    if (const BonkFnEntry* e = FindWrapper(target))
    {
        e->fn(cpu);
        return;
    }
    census::Record(kind, target, (u64)caller);
    if (BonkThunk thunk = FindThunk(target))
    {
        thunk(cpu, target);
        return;
    }
    Untyped(cpu, target, kind == census::Call ? "indirect call" : "indirect jump", caller);
}

extern "C" void bonk_call(BonkCpu* cpu, u64 target)
{
    Dispatch(cpu, target, __builtin_return_address(0), census::Call);
}

extern "C" void bonk_jump(BonkCpu* cpu)
{
    Dispatch(cpu, cpu->target, __builtin_return_address(0), census::Jump);
}

extern "C" void bonk_bad_jump(BonkCpu* cpu, u64 from, u64 target)
{
    Fatal("bad jump at 0x%llx to %p (rsp %p)", (unsigned long long)from, (void*)target, (void*)cpu->gpr[4]);
}

// ---------------------------------------------------------------------------------------------------------------
// Native → translated (entry stubs: r11 = translated function, then bonk_entry in bonk_lb_asm.S)
// ---------------------------------------------------------------------------------------------------------------
#if BONK_SYSV_PASSTHROUGH
/// System V entry of unknown signature (x86-64 only): reverse P/Invoke wrappers until they get typed entries.
extern "C" void bonk_entry_c(SaveArea* s, const u64* nativeStackArgs)
{
    census::Record(census::Entry, s->r11, nativeStackArgs[-1]);
    if (g_strict) Fatal("untyped native entry into translated function %p", (void*)s->r11);
    u64 saved;
    BonkCpu* cpu = bonk_guest_enter(&saved);
    struct Restore { u64 saved; ~Restore() { bonk_guest_leave(saved); } } restore{saved};
    u64 rsp = cpu->gpr[4];
    std::memcpy((void*)(rsp + 8), nativeStackArgs, 16 * 8);
    cpu->gpr[7] = s->rdi;
    cpu->gpr[6] = s->rsi;
    cpu->gpr[2] = s->rdx;
    cpu->gpr[1] = s->rcx;
    cpu->gpr[8] = s->r8;
    cpu->gpr[9] = s->r9;
    cpu->gpr[0] = s->rax;
    cpu->gpr[4] = rsp;
    for (int i = 0; i < 8; i++) cpu->xmm[i] = s->xmm[i];
    ((BonkFn)s->r11)(cpu);
    s->rax = cpu->gpr[0];
    s->rdx = cpu->gpr[2];
    s->xmm[0] = cpu->xmm[0];
    s->xmm[1] = cpu->xmm[1];
}

#endif

__attribute__((constructor)) static void BonkPortInit()
{
    g_verbose = std::getenv("BONK_LB_VERBOSE") != nullptr;
    g_strict = std::getenv("BONK_STRICT") != nullptr;
    if (const char* mb = std::getenv("BONK_LB_STACK")) g_stackSize = std::strtoull(mb, nullptr, 10) << 20;
    census::Start();
}
