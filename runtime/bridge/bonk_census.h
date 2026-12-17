// bonk_census.h: records every crossing between native and translated code (shared by the loopback and re-host
// runtimes). Include after the definitions of bonk_image_base, bonk_fn_table and bonk_fn_count.
//
// BONK_LB_CENSUS=<file> enables it; the table is written as TSV every 30 s and at exit. The crossings are what the iOS
// runtime has to bridge by signature.
#pragma once
#include "xlat/bonk_xlat.h"
#include <dlfcn.h>
#include <sys/mman.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

extern "C" u64 bonk_image_size; // 0 when the image is a loaded module (loopback)

namespace census
{
namespace
{
// entry:  native code called a translated function   (callee = translated function, caller = native return address)
// direct: translated code called a bridged import/runtime function (callee = native target, caller = translated code)
// call / jump: an indirect call / jump in translated code reached native code
enum Kind : u32 { Entry = 1, Direct = 2, Call = 3, Jump = 4 };
const char* const kKindNames[] = {"?", "entry", "direct", "call", "jump"};

struct Slot
{
    std::atomic<u64> key;
    u64 callee, caller;
    u32 kind;
    std::atomic<u32> ready;
    std::atomic<u64> count;
};
constexpr u64 kSlots = 1ull << 21;
Slot* g_slots = nullptr;
const char* g_path = nullptr;
std::atomic<bool> g_full{false};
std::mutex g_dumpMu;

inline u64 Mix(u64 x)
{
    x ^= x >> 33;
    x *= 0xff51afd7ed558ccdull;
    x ^= x >> 33;
    x *= 0xc4ceb9fe1a85ec53ull;
    x ^= x >> 33;
    return x;
}

/// Lock-free: the first thread to see a (kind, callee, caller) claims a slot by its 64-bit hash.
inline void Record(u32 kind, u64 callee, u64 caller)
{
    if (!g_slots) return;
    u64 key = Mix(callee ^ Mix(caller * 8 + kind)) | 1;
    for (u64 i = key & (kSlots - 1), n = 0; n < 256; i = (i + 1) & (kSlots - 1), n++)
    {
        Slot& s = g_slots[i];
        u64 cur = s.key.load(std::memory_order_relaxed);
        if (cur == 0 && s.key.compare_exchange_strong(cur, key))
        {
            s.callee = callee;
            s.caller = caller;
            s.kind = kind;
            s.ready.store(1, std::memory_order_release);
            cur = key;
        }
        if (cur == key)
        {
            s.count.fetch_add(1, std::memory_order_relaxed);
            return;
        }
    }
    g_full.store(true, std::memory_order_relaxed);
}

struct HostFn
{
    u64 host, va;
};

/// Module, offset and symbol of an address. Translated code is reported as module "xlat" with the guest address
/// of the containing function; GameAssembly.so offsets are image virtual addresses.
void Describe(std::string& out, u64 addr, const std::vector<HostFn>& fns, u64 selfBase)
{
    char buf[512];
    Dl_info di{};
    if (bonk_image_size && addr - bonk_image_base < bonk_image_size)
    {
        std::snprintf(buf, sizeof buf, "image\t0x%llx\t?", (unsigned long long)(addr - bonk_image_base));
        out += buf;
        return;
    }
    if (!dladdr((void*)addr, &di) || !di.dli_fbase)
    {
        std::snprintf(buf, sizeof buf, "?\t0x%llx\t?", (unsigned long long)addr);
        out += buf;
        return;
    }
    if ((u64)di.dli_fbase == selfBase)
    {
        auto it = std::upper_bound(fns.begin(), fns.end(), addr, [](u64 a, const HostFn& f) { return a < f.host; });
        if (it != fns.begin())
        {
            --it;
            std::snprintf(buf, sizeof buf, "xlat\t0x%llx\t+0x%llx", (unsigned long long)it->va, (unsigned long long)(addr - it->host));
            out += buf;
            return;
        }
    }
    const char* file = di.dli_fname ? di.dli_fname : "?";
    if (const char* slash = std::strrchr(file, '/')) file = slash + 1;
    u64 base = std::strstr(file, "GameAssembly.so") ? bonk_image_base : (u64)di.dli_fbase;
    if (di.dli_sname && di.dli_saddr)
        std::snprintf(buf, sizeof buf, "%s\t0x%llx\t%s+0x%llx", file, (unsigned long long)(addr - base), di.dli_sname,
                      (unsigned long long)(addr - (u64)di.dli_saddr));
    else
        std::snprintf(buf, sizeof buf, "%s\t0x%llx\t?", file, (unsigned long long)(addr - base));
    out += buf;
}

void Dump()
{
    // Only the process that loaded GameAssembly.so writes (the player also starts helper processes).
    if (!g_slots || !g_path || !bonk_image_base) return;
    std::lock_guard<std::mutex> lock(g_dumpMu);
    std::vector<HostFn> fns;
    fns.reserve(bonk_fn_count);
    for (u64 i = 0; i < bonk_fn_count; i++) fns.push_back({(u64)bonk_fn_table[i].fn, bonk_fn_table[i].va});
    std::sort(fns.begin(), fns.end(), [](const HostFn& a, const HostFn& b) { return a.host < b.host; });
    Dl_info self{};
    dladdr((void*)&Dump, &self);
    std::string out = "kind\tcount\tcallee_module\tcallee_offset\tcallee_symbol\tcaller_module\tcaller_offset\tcaller_symbol\n";
    if (g_full.load()) out += "# table full: some crossings were not recorded\n";
    for (u64 i = 0; i < kSlots; i++)
    {
        Slot& s = g_slots[i];
        if (!s.ready.load(std::memory_order_acquire)) continue;
        out += kKindNames[s.kind];
        out += '\t';
        out += std::to_string(s.count.load(std::memory_order_relaxed));
        out += '\t';
        Describe(out, s.callee, fns, (u64)self.dli_fbase);
        out += '\t';
        Describe(out, s.caller, fns, (u64)self.dli_fbase);
        out += '\n';
    }
    std::string tmp = std::string(g_path) + ".tmp";
    if (FILE* f = std::fopen(tmp.c_str(), "w"))
    {
        std::fwrite(out.data(), 1, out.size(), f);
        std::fclose(f);
        std::rename(tmp.c_str(), g_path);
    }
}

void Start()
{
    g_path = std::getenv("BONK_LB_CENSUS");
    if (!g_path) return;
    void* p = mmap(nullptr, kSlots * sizeof(Slot), PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
    if (p == MAP_FAILED) { std::perror("bonk: census table"); return; }
    g_slots = (Slot*)p;
    std::atexit(Dump);
    std::thread([] {
        for (;;)
        {
            std::this_thread::sleep_for(std::chrono::seconds(30));
            Dump();
        }
    }).detach();
    std::fprintf(stderr, "[bonk] census -> %s\n", g_path);
}
} // namespace
} // namespace census
