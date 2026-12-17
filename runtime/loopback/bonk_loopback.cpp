// bonk_loopback.cpp: runs translated code inside the real Linux IL2CPP player (LD_PRELOAD).
//
// When the player dlopen()s GameAssembly.so, the entry of every translated function is patched with a jump to a
// stub that enters its translation (bonk_entry). Translated code calls translated code directly. It calls the
// runtime, imports and anything else native through bonk_native_call, which runs the original code. Guest stacks
// are per-thread blocks from il2cpp_gc_alloc_fixed, so the GC scans them.
//
// Environment:
//   BONK_LB_DISABLE=1     load but patch nothing (checks the harness itself)
//   BONK_LB_ONLY=<file>   patch only the functions listed (hex addresses, one per line)
//   BONK_LB_SKIP=<file>   never patch the functions listed
//   BONK_LB_RANGE=a:b     patch only table entries a..b-1 (bisect by index)
//   BONK_LB_STACK=<MB>    guest stack size per thread (default 8)
//   BONK_LB_VERBOSE=1     log what happens
//   BONK_LB_CENSUS=<file> record every native<->translated crossing (kind, callee, caller, count) as TSV, written
//                         every 30 s and at exit. These crossings are what the iOS runtime must bridge by signature.
#include "xlat/bonk_xlat.h"
#include <dlfcn.h>
#include <link.h>
#include <sys/mman.h>
#include <unistd.h>
#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_set>
#include <vector>

extern "C" u64 bonk_image_base = 0;
extern "C" u64 bonk_image_size = 0;

struct BonkFnEntry
{
    u64 va;
    u64 size;
    BonkFn fn;
};
extern "C" const BonkFnEntry bonk_fn_table[]; // generated, sorted by va
extern "C" const u64 bonk_fn_count;

extern "C" void bonk_native_call(BonkCpu* cpu, u64 target);
extern "C" void bonk_entry();

namespace
{
bool g_verbose = false;
u64 g_stackSize = 8ull << 20;
void* (*g_gcAllocFixed)(size_t) = nullptr;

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

struct Thread
{
    alignas(64) BonkCpu cpu;
    u64 guestLo = 0, guestHi = 0;
    u64 guestTop = 0;     // where a new (nested) guest frame starts
    bool scanned = false; // guest stack is GC memory (scanned for roots)
};
thread_local Thread* t_thread = nullptr;
size_t (*g_gcHeapSize)() = nullptr;

void SetStack(Thread& t, void* stack, bool scanned)
{
    t.guestLo = (u64)stack;
    t.guestHi = ((u64)stack + g_stackSize - 256) & ~15ull;
    t.guestTop = t.guestHi;
    t.scanned = scanned;
}

/// Allocates guest stacks from the GC (so object pointers spilled there are roots) once the GC is running.
/// Before that, a thread gets plain memory and switches at its next outermost entry (no guest frames live).
void EnsureScannedStack(Thread& t)
{
    if (t.scanned || t.guestTop != t.guestHi || !g_gcAllocFixed || !g_gcHeapSize || g_gcHeapSize() == 0) return;
    void* stack = g_gcAllocFixed(g_stackSize);
    if (!stack) return;
    void* old = (void*)t.guestLo;
    SetStack(t, stack, true);
    if (old) munmap(old, g_stackSize);
    Log("thread %ld: guest stack %p is GC-scanned", (long)gettid(), stack);
}

Thread& CurrentThread()
{
    if (t_thread) return *t_thread;
    auto* t = new Thread();
    std::memset(&t->cpu, 0, sizeof t->cpu);
    void* stack = mmap(nullptr, g_stackSize, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (stack == MAP_FAILED) { std::fprintf(stderr, "bonk: cannot allocate a guest stack\n"); std::abort(); }
    SetStack(*t, stack, false);
    t_thread = t;
    Log("thread %ld: guest stack %p (%llu MB)", (long)gettid(), stack, (unsigned long long)(g_stackSize >> 20));
    return *t;
}

const BonkFnEntry* Find(u64 va)
{
    const BonkFnEntry* end = bonk_fn_table + bonk_fn_count;
    const BonkFnEntry* e = std::lower_bound(bonk_fn_table, end, va, [](const BonkFnEntry& x, u64 v) { return x.va < v; });
    return e != end && e->va == va ? e : nullptr;
}

struct SaveArea
{
    u64 rdi, rsi, rdx, rcx, r8, r9, rax, r11;
    u32x4 xmm[8];
};
static_assert(sizeof(SaveArea) == 192, "matches bonk_lb_asm.S");
} // namespace

#include "bridge/bonk_census.h"

// ---------------------------------------------------------------------------------------------------------------
// Translated → native
// ---------------------------------------------------------------------------------------------------------------
static void Bridge(BonkCpu* cpu, u64 target)
{
    Thread& t = CurrentThread();
    // A translated function the native callee calls back into gets its guest frame below ours.
    struct Restore { Thread& t; u64 top; ~Restore() { t.guestTop = top; } } restore{t, t.guestTop};
    t.guestTop = (cpu->gpr[4] - 128) & ~15ull;
    bonk_native_call(cpu, target);
}

extern "C" void bonk_bridge(BonkCpu* cpu, u64 target)
{
    census::Record(census::Direct, target, (u64)__builtin_return_address(0));
    Bridge(cpu, target);
}

/// True if va lies in an executable mapping (cached parse of /proc/self/maps, refreshed on a miss).
static bool IsExecutable(u64 va)
{
    static std::mutex mu;
    static std::vector<std::pair<u64, u64>> ranges;
    std::lock_guard<std::mutex> lock(mu);
    for (int pass = 0; pass < 2; pass++)
    {
        for (auto& [lo, hi] : ranges)
            if (va >= lo && va < hi) return true;
        if (pass == 1) break;
        ranges.clear();
        if (FILE* f = std::fopen("/proc/self/maps", "r"))
        {
            char line[512];
            while (std::fgets(line, sizeof line, f))
            {
                unsigned long long lo, hi;
                char perms[8] = {};
                if (std::sscanf(line, "%llx-%llx %7s", &lo, &hi, perms) == 3 && perms[2] == 'x') ranges.emplace_back(lo, hi);
            }
            std::fclose(f);
        }
    }
    return false;
}

/// Aborts with a diagnostic if an indirect call/jump target is not executable code.
static void CheckTarget(BonkCpu* cpu, u64 target, void* caller, const char* kind)
{
    if (IsExecutable(target)) return;
    Dl_info self{};
    dladdr((void*)&CheckTarget, &self);
    std::fprintf(stderr, "bonk: %s to %p, which is not code (caller %s+0x%llx; look it up with nm)\n  guest rsp %p:",
                 kind, (void*)target, self.dli_fname ? self.dli_fname : "?", (unsigned long long)((u64)caller - (u64)self.dli_fbase),
                 (void*)cpu->gpr[4]);
    for (int i = 0; i < 8; i++) std::fprintf(stderr, " %llx", (unsigned long long)ld64(cpu->gpr[4] + 8 * i));
    std::fprintf(stderr, "\n  regs:");
    for (int i = 0; i < 16; i++) std::fprintf(stderr, " %llx", (unsigned long long)cpu->gpr[i]);
    std::fprintf(stderr, "\n");
    std::abort();
}

static inline void Dispatch(BonkCpu* cpu, u64 target, void* caller, census::Kind kind)
{
    if (target - bonk_image_base < (1ull << 40))
        if (const BonkFnEntry* e = Find(target - bonk_image_base))
        {
            e->fn(cpu);
            return;
        }
    CheckTarget(cpu, target, caller, kind == census::Call ? "indirect call" : "indirect jump");
    census::Record(kind, target, (u64)caller);
    Bridge(cpu, target);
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
    std::fprintf(stderr, "bonk: bad jump at 0x%llx to %p (rsp %p)\n", (unsigned long long)from, (void*)target, (void*)cpu->gpr[4]);
    std::abort();
}

// ---------------------------------------------------------------------------------------------------------------
// Native → translated
// ---------------------------------------------------------------------------------------------------------------
extern "C" void bonk_entry_c(SaveArea* s, const u64* nativeStackArgs)
{
    census::Record(census::Entry, s->r11, nativeStackArgs[-1]); // [rbp+8] in bonk_entry: the native return address
    Thread& t = CurrentThread();
    EnsureScannedStack(t);
    BonkCpu* cpu = &t.cpu;
    u64 rsp = ((t.guestTop - 16 * 8) & ~15ull) - 8; // rsp % 16 == 8 at function entry, like after a call
    if (rsp < t.guestLo + 4096) { std::fprintf(stderr, "bonk: guest stack overflow\n"); std::abort(); }
    std::memcpy((void*)(rsp + 8), nativeStackArgs, 16 * 8);
    st64(rsp, 0); // guest return address: none (returns to native code)
    cpu->gpr[7] = s->rdi;
    cpu->gpr[6] = s->rsi;
    cpu->gpr[2] = s->rdx;
    cpu->gpr[1] = s->rcx;
    cpu->gpr[8] = s->r8;
    cpu->gpr[9] = s->r9;
    cpu->gpr[0] = s->rax;
    cpu->gpr[4] = rsp;
    for (int i = 0; i < 8; i++) cpu->xmm[i] = s->xmm[i];
    // Nested native→translated entries made while this runs start below this frame's arguments.
    struct Restore { Thread& t; u64 top; ~Restore() { t.guestTop = top; } } restore{t, t.guestTop};
    t.guestTop = rsp - 128;
    ((BonkFn)s->r11)(cpu);
    s->rax = cpu->gpr[0];
    s->rdx = cpu->gpr[2];
    s->xmm[0] = cpu->xmm[0];
    s->xmm[1] = cpu->xmm[1];
}

// ---------------------------------------------------------------------------------------------------------------
// Startup: patch GameAssembly.so when the player loads it
// ---------------------------------------------------------------------------------------------------------------
namespace
{
std::unordered_set<u64> ReadAddressFile(const char* path)
{
    std::unordered_set<u64> out;
    std::ifstream in(path);
    std::string line;
    while (std::getline(in, line))
        if (!line.empty()) out.insert(std::stoull(line, nullptr, 16));
    return out;
}

/// Maps RWX memory for entry stubs within ±2 GB of the image, so a 5-byte jmp rel32 reaches them.
u8* MapNear(u64 lo, u64 hi, size_t size)
{
    for (u64 hint = (hi + 0xffff) & ~0xffffull; hint < lo + (1ull << 31) - size; hint += 1 << 24)
    {
        void* p = mmap((void*)hint, size, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
        if (p != MAP_FAILED) return (u8*)p;
    }
    return nullptr;
}

void PatchImage(void* handle)
{
    link_map* lm = nullptr;
    if (dlinfo(handle, RTLD_DI_LINKMAP, &lm) != 0 || !lm) { std::fprintf(stderr, "bonk: dlinfo failed\n"); return; }
    bonk_image_base = (u64)lm->l_addr;
    g_gcAllocFixed = (void* (*)(size_t))dlsym(handle, "il2cpp_gc_alloc_fixed");
    g_gcHeapSize = (size_t (*)())dlsym(handle, "il2cpp_gc_get_heap_size");
    if (const char* mb = std::getenv("BONK_LB_STACK")) g_stackSize = std::strtoull(mb, nullptr, 10) << 20;
    std::fprintf(stderr, "[bonk] GameAssembly.so at %p, %llu translated functions\n", (void*)bonk_image_base, (unsigned long long)bonk_fn_count);
    if (std::getenv("BONK_LB_DISABLE")) { std::fprintf(stderr, "[bonk] patching disabled\n"); return; }

    std::unordered_set<u64> only, skip;
    if (const char* f = std::getenv("BONK_LB_ONLY")) only = ReadAddressFile(f);
    if (const char* f = std::getenv("BONK_LB_SKIP")) skip = ReadAddressFile(f);
    u64 from = 0, to = bonk_fn_count;
    if (const char* r = std::getenv("BONK_LB_RANGE")) std::sscanf(r, "%llu:%llu", (unsigned long long*)&from, (unsigned long long*)&to);

    u64 lo = bonk_image_base + bonk_fn_table[0].va;
    u64 hi = bonk_image_base + bonk_fn_table[bonk_fn_count - 1].va + bonk_fn_table[bonk_fn_count - 1].size;
    const size_t stubSize = 32;
    u8* stubs = MapNear(lo, hi, (size_t)bonk_fn_count * stubSize);
    if (!stubs) { std::fprintf(stderr, "bonk: cannot map entry stubs near the image\n"); return; }

    long page = sysconf(_SC_PAGESIZE);
    u64 plo = lo & ~(u64)(page - 1), phi = (hi + page - 1) & ~(u64)(page - 1);
    if (mprotect((void*)plo, phi - plo, PROT_READ | PROT_WRITE | PROT_EXEC) != 0) { std::perror("bonk: mprotect"); return; }
    u64 patched = 0, tooSmall = 0;
    for (u64 i = from; i < to && i < bonk_fn_count; i++)
    {
        const BonkFnEntry& e = bonk_fn_table[i];
        if ((!only.empty() && !only.count(e.va)) || skip.count(e.va)) continue;
        if (e.size < 5) { tooSmall++; continue; }
        u8* stub = stubs + i * stubSize;
        // movabs r11, fn ; movabs r10, bonk_entry ; jmp r10
        u64 fn = (u64)e.fn, entry = (u64)&bonk_entry;
        stub[0] = 0x49; stub[1] = 0xBB; std::memcpy(stub + 2, &fn, 8);
        stub[10] = 0x49; stub[11] = 0xBA; std::memcpy(stub + 12, &entry, 8);
        stub[20] = 0x41; stub[21] = 0xFF; stub[22] = 0xE2;
        u8* at = (u8*)(bonk_image_base + e.va);
        i32 rel = (i32)((i64)stub - (i64)(at + 5));
        at[0] = 0xE9;
        std::memcpy(at + 1, &rel, 4);
        patched++;
    }
    mprotect((void*)plo, phi - plo, PROT_READ | PROT_EXEC);
    __builtin___clear_cache((char*)plo, (char*)phi);
    std::fprintf(stderr, "[bonk] patched %llu functions (%llu too small to patch)\n", (unsigned long long)patched, (unsigned long long)tooSmall);
}

std::once_flag g_patchOnce;
} // namespace

extern "C" void* dlopen(const char* file, int mode)
{
    static auto realDlopen = (void* (*)(const char*, int))dlsym(RTLD_NEXT, "dlopen");
    void* h = realDlopen(file, mode);
    if (h && file && std::strstr(file, "GameAssembly.so"))
        std::call_once(g_patchOnce, [h] { PatchImage(h); });
    return h;
}

__attribute__((constructor)) static void BonkLoopbackInit()
{
    g_verbose = std::getenv("BONK_LB_VERBOSE") != nullptr;
    census::Start();
    Log("loopback runtime loaded");
}
