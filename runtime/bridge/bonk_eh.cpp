// bonk_eh.cpp: C++ exception support for translated code (shared by the Linux loopback and iOS runtimes).
//
// A translated call site inside a guest try range is wrapped in a C++ try/catch. The catch handler calls
// bonk_eh_landing(), which keeps the in-flight exception and returns a token, and then enters the guest landing pad
// with rax = token and rdx = selector. The guest landing pad then calls the C++ ABI functions below, which work on
// the kept exception instead of the native unwinder's state:
//   __cxa_begin_catch(token) -> pointer to the thrown object (Il2CppExceptionWrapper { Il2CppException* ex; })
//   __cxa_end_catch()        -> releases it
//   _Unwind_Resume(token)    -> rethrows it (end of a cleanup pad)
//   __cxa_rethrow()          -> rethrows the exception being handled
//   __cxa_allocate_exception + __cxa_throw -> throws a real C++ Il2CppExceptionWrapper
// Each shim has the translated-code calling convention: arguments in cpu->gpr (SysV order), result in cpu->gpr[0].
#include "xlat/bonk_xlat.h"
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <exception>
#include <vector>

// libil2cpp's exception carrier. Catch clauses match on the std::type_info name, so only the name has to agree.
class Il2CppExceptionWrapper
{
public:
    void* ex;
};

namespace
{
struct EhState
{
    std::exception_ptr inflight;            // set by bonk_eh_landing, consumed by begin_catch / _Unwind_Resume
    std::vector<std::exception_ptr> caught; // pushed by begin_catch, popped by end_catch
};
thread_local EhState g_eh;

// Both libstdc++ and libc++ represent exception_ptr as a pointer to the thrown object.
void* ThrownObject(const std::exception_ptr& p)
{
    void* o;
    static_assert(sizeof(p) == sizeof(o), "exception_ptr layout");
    std::memcpy(&o, &p, sizeof o);
    return o;
}

[[noreturn]] void Fatal(const char* what)
{
    std::fprintf(stderr, "bonk: %s\n", what);
    std::abort();
}
} // namespace

extern "C" u64 bonk_eh_landing()
{
    g_eh.inflight = std::current_exception();
    return (u64)&g_eh.inflight;
}

extern "C" void bonk_plt___cxa_begin_catch(BonkCpu* cpu)
{
    if (!g_eh.inflight) Fatal("__cxa_begin_catch without an exception in flight");
    g_eh.caught.push_back(g_eh.inflight);
    g_eh.inflight = nullptr;
    cpu->gpr[0] = (u64)ThrownObject(g_eh.caught.back());
}

extern "C" void bonk_plt___cxa_end_catch(BonkCpu*)
{
    if (!g_eh.caught.empty()) g_eh.caught.pop_back();
}

extern "C" void bonk_plt__Unwind_Resume(BonkCpu*)
{
    std::exception_ptr p = g_eh.inflight;
    g_eh.inflight = nullptr;
    if (!p) Fatal("_Unwind_Resume without an exception in flight");
    std::rethrow_exception(p);
}

extern "C" void bonk_plt___cxa_rethrow(BonkCpu*)
{
    if (g_eh.caught.empty()) Fatal("__cxa_rethrow outside a handler");
    std::rethrow_exception(g_eh.caught.back());
}

extern "C" void bonk_plt___cxa_allocate_exception(BonkCpu* cpu)
{
    void* p = std::calloc(1, cpu->gpr[7] ? cpu->gpr[7] : 1);
    if (!p) Fatal("out of memory allocating an exception");
    cpu->gpr[0] = (u64)p;
}

extern "C" void bonk_plt___cxa_free_exception(BonkCpu* cpu)
{
    std::free((void*)cpu->gpr[7]);
}

extern "C" void bonk_plt___cxa_throw(BonkCpu* cpu)
{
    void* obj = (void*)cpu->gpr[7];
    u64 tinfo = cpu->gpr[6];
    // Itanium std::type_info: { vtable*, const char* name }. A leading '*' marks a unique (internal) name.
    const char* name = tinfo ? *(const char* const*)(tinfo + 8) : nullptr;
    if (name && *name == '*') name++;
    if (name && std::strcmp(name, "22Il2CppExceptionWrapper") == 0)
    {
        Il2CppExceptionWrapper w{*(void**)obj};
        std::free(obj);
        throw w;
    }
    std::fprintf(stderr, "bonk: __cxa_throw of unsupported type %s\n", name ? name : "?");
    std::abort();
}
