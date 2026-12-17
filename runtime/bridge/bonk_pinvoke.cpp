// bonk_pinvoke.cpp: P/Invokes into native libraries the target platform does not have.
//
// Generated code resolves P/Invoke targets by library and entry point name at first use. On iOS the game's desktop
// libraries (Steam, libudev, SDL2, ...) do not exist, so such names resolve to a stub instead: a unique address that
// translated code calls through Dispatch, which finds the stub's guest-convention handler. A stub returns 0 in rax and
// xmm0, which these APIs report as "not available" (no Steam, no input devices). The first call to each is logged.
//
// On Linux the real libraries are used unless BONK_IOS_SHIMS=1, which applies the iOS policy for testing.
#include "xlat/bonk_xlat.h"
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <unordered_map>

typedef void (*BonkThunk)(BonkCpu* cpu, u64 fn);
extern "C" void bonk_register_native(u64 fn, BonkThunk thunk);

namespace
{
/// Libraries every supported platform provides (calls go to the real function through a typed bridge).
const char* const kSystemLibraries[] = {"libc", "libc.so.6", "libm", "libm.so.6", "libdl.so.2", "libpthread.so.0", "__Internal"};

bool UseShims()
{
#if defined(__APPLE__)
    return true;
#else
    static const bool shims = std::getenv("BONK_IOS_SHIMS") != nullptr;
    return shims;
#endif
}

struct Stub
{
    std::string name; // "library!entry"
    bool logged = false;
};

std::mutex g_mu;
std::unordered_map<std::string, Stub*> g_stubs;

void ReturnZero(BonkCpu* cpu, u64 fn)
{
    Stub* stub = (Stub*)fn;
    if (!stub->logged)
    {
        stub->logged = true;
        std::fprintf(stderr, "[bonk] P/Invoke %s is not available on this platform; returning 0\n", stub->name.c_str());
    }
    cpu->gpr[0] = 0;
    cpu->gpr[2] = 0;
    cpu->xmm[0] = u32x4{0, 0, 0, 0};
}
} // namespace

/// Called by the il2cpp_codegen_resolve bridge before the runtime resolves a P/Invoke. Returns a stub address, or 0 to
/// resolve the real function.
extern "C" u64 bonk_pinvoke_stub(const char* module, size_t moduleLength, const char* entry, size_t entryLength)
{
    if (!UseShims()) return 0;
    std::string lib(module, moduleLength);
    for (const char* system : kSystemLibraries)
        if (lib == system) return 0;
    std::string key = lib + "!" + std::string(entry, entryLength);
    std::lock_guard<std::mutex> lock(g_mu);
    Stub*& stub = g_stubs[key];
    if (!stub)
    {
        stub = new Stub{key};
        // The stub object's address is the "function": unique, never executed, mapped to its handler.
        bonk_register_native((u64)stub, ReturnZero);
    }
    return (u64)stub;
}
