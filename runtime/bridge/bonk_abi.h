// bonk_abi.h: typed crossings between translated code (x86-64 System V convention, state in a BonkCpu) and native
// code (whatever the host compiler uses: System V on x86-64 Linux, AAPCS64 on iOS).
//
// Translated → native: read the arguments of a known C/C++ signature from the guest registers and stack in System V
// order, call the native function with an ordinary typed C++ call (the compiler does the native convention), and put
// the result where a System V caller expects it.
// Native → translated: the reverse, for entry points with known signatures (invokers, module initializers, ...).
//
// Only scalars (integers, enums, bool, float, double, pointers, references) are handled generically. A structure
// passed or returned by value needs a generated bridge that knows its layout; using one here is a compile error.
#pragma once
#include "xlat/bonk_xlat.h"
#include <cstring>
#include <tuple>
#include <type_traits>
#include <utility>

// Implemented by the platform runtime (runtime/rehost/bonk_rehost.cpp).
extern "C" u64 bonk_native_enter(BonkCpu* cpu); // before native code runs: callbacks nest below the guest frame
extern "C" void bonk_native_leave(u64 saved);
extern "C" BonkCpu* bonk_guest_enter(u64* saved); // a guest frame for a native → translated call
extern "C" void bonk_guest_leave(u64 saved);

namespace bonk
{
template <class T>
inline constexpr bool kScalar = std::is_integral_v<T> || std::is_enum_v<T> || std::is_pointer_v<T> || std::is_null_pointer_v<T>;
template <class T>
inline constexpr bool kAlwaysFalse = false;

struct NativeScope
{
    u64 saved;
    explicit NativeScope(BonkCpu* cpu) : saved(bonk_native_enter(cpu)) {}
    ~NativeScope() { bonk_native_leave(saved); }
    NativeScope(const NativeScope&) = delete;
    NativeScope& operator=(const NativeScope&) = delete;
};

struct GuestScope
{
    u64 saved;
    BonkCpu* cpu;
    GuestScope() : cpu(bonk_guest_enter(&saved)) {}
    ~GuestScope() { bonk_guest_leave(saved); }
    GuestScope(const GuestScope&) = delete;
    GuestScope& operator=(const GuestScope&) = delete;
};

/// System V argument order: integer class in rdi, rsi, rdx, rcx, r8, r9; SSE class in xmm0-7; the rest on the stack
/// in parameter order, one 8-byte slot each.
struct SysVArgs
{
    static constexpr u8 kGpr[6] = {7, 6, 2, 1, 8, 9};
    BonkCpu* cpu;
    int g = 0, x = 0;
    u64 sp; // next stack argument
    explicit SysVArgs(BonkCpu* c) : cpu(c), sp(c->gpr[4] + 8) {}

    u64 Gpr()
    {
        if (g < 6) return cpu->gpr[kGpr[g++]];
        u64 v = ld64(sp);
        sp += 8;
        return v;
    }
    u64 Xmm()
    {
        if (x < 8) return lo64(cpu->xmm[x++]);
        u64 v = ld64(sp);
        sp += 8;
        return v;
    }

    template <class T>
    T Get()
    {
        using U = std::remove_cv_t<T>;
        if constexpr (std::is_reference_v<T>) return *(std::remove_reference_t<T>*)(uintptr_t)Gpr();
        else if constexpr (std::is_same_v<U, bool>) return (u8)Gpr() != 0;
        else if constexpr (std::is_same_v<U, float>) return f32((u32)Xmm());
        else if constexpr (std::is_same_v<U, double>) return f64(Xmm());
        else if constexpr (std::is_pointer_v<U>) return (U)(uintptr_t)Gpr();
        else if constexpr (kScalar<U>) return (U)Gpr();
        else static_assert(kAlwaysFalse<T>, "structure passed by value: needs a generated bridge");
    }
};

/// A pointer argument whose exact pointee type is left to the callee's declaration. The reference build's spellings
/// are x86-64 Linux ones, where int64_t and intptr_t are both long; on iOS int64_t is long long, so a pointer to one
/// does not convert to a pointer to the other. Overload resolution still sees the other parameters' exact types.
struct AnyPtr
{
    u64 v;
    template <class T>
    operator T*() const { return (T*)(uintptr_t)v; }
};

/// Writes arguments for a translated callee (native → translated).
struct SysVPut
{
    BonkCpu* cpu;
    int g = 0, x = 0;
    u64 sp;
    explicit SysVPut(BonkCpu* c) : cpu(c), sp(c->gpr[4] + 8) {}

    void Gpr(u64 v)
    {
        if (g < 6) cpu->gpr[SysVArgs::kGpr[g++]] = v;
        else { st64(sp, v); sp += 8; }
    }
    void Xmm(u64 v)
    {
        if (x < 8) cpu->xmm[x++] = u32x4{(u32)v, (u32)(v >> 32), 0, 0};
        else { st64(sp, v); sp += 8; }
    }

    template <class T>
    void Put(T v)
    {
        using U = std::remove_cv_t<T>;
        if constexpr (std::is_same_v<U, float>) Xmm(b32(v));
        else if constexpr (std::is_same_v<U, double>) Xmm(b64(v));
        else if constexpr (std::is_same_v<U, bool>) Gpr(v ? 1 : 0);
        else if constexpr (std::is_pointer_v<U>) Gpr((u64)(uintptr_t)v);
        else if constexpr (std::is_integral_v<U> && std::is_signed_v<U>) Gpr((u64)(i64)v);
        else if constexpr (std::is_integral_v<U>) Gpr((u64)v);
        else if constexpr (std::is_enum_v<U>) Put((std::underlying_type_t<U>)v);
        else static_assert(kAlwaysFalse<T>, "structure passed by value: needs a generated bridge");
    }
};

/// Stores a native result where a System V caller looks for it (narrow integers extended to 64 bits).
template <class R>
void SetReturn(BonkCpu* cpu, R r)
{
    using U = std::remove_cv_t<R>;
    if constexpr (std::is_same_v<U, bool>) cpu->gpr[0] = r ? 1 : 0;
    else if constexpr (std::is_same_v<U, float>) cpu->xmm[0] = u32x4{b32(r), 0, 0, 0};
    else if constexpr (std::is_same_v<U, double>) cpu->xmm[0] = u32x4{(u32)b64(r), (u32)(b64(r) >> 32), 0, 0};
    else if constexpr (std::is_pointer_v<U> || std::is_null_pointer_v<U>) cpu->gpr[0] = (u64)(uintptr_t)r;
    else if constexpr (std::is_integral_v<U> && std::is_signed_v<U>) cpu->gpr[0] = (u64)(i64)r;
    else if constexpr (std::is_integral_v<U>) cpu->gpr[0] = (u64)r;
    else if constexpr (std::is_enum_v<U>) SetReturn<std::underlying_type_t<U>>(cpu, (std::underlying_type_t<U>)r);
    else static_assert(kAlwaysFalse<R>, "structure returned by value: needs a generated bridge");
}

template <class R>
R GetReturn(BonkCpu* cpu)
{
    using U = std::remove_cv_t<R>;
    if constexpr (std::is_void_v<U>) return;
    else if constexpr (std::is_same_v<U, bool>) return (u8)cpu->gpr[0] != 0;
    else if constexpr (std::is_same_v<U, float>) return f32(cpu->xmm[0][0]);
    else if constexpr (std::is_same_v<U, double>) return f64(lo64(cpu->xmm[0]));
    else if constexpr (std::is_pointer_v<U>) return (U)(uintptr_t)cpu->gpr[0];
    else if constexpr (kScalar<U>) return (U)cpu->gpr[0];
    else static_assert(kAlwaysFalse<R>, "structure returned by value: needs a generated bridge");
}

/// Runs a native call expression (arguments already read) and stores its result.
template <class F>
void Call(BonkCpu* cpu, F&& f)
{
    using R = decltype(f());
    if constexpr (std::is_void_v<R>) f();
    else if constexpr (std::is_reference_v<R>) cpu->gpr[0] = (u64)(uintptr_t)&f();
    else SetReturn<R>(cpu, f());
}

/// Calls a native function through a typed pointer with the guest's arguments.
template <class R, class... A>
void CallFn(BonkCpu* cpu, R (*fn)(A...))
{
    NativeScope scope(cpu);
    SysVArgs a(cpu);
    std::tuple<A...> args{a.template Get<A>()...}; // braced initialization: read in parameter order
    Call(cpu, [&]() -> decltype(auto) { return std::apply(fn, args); });
}

/// Bridge for an indirect call to a native function of a known scalar signature.
template <class Sig>
void Indirect(BonkCpu* cpu, u64 fn)
{
    CallFn(cpu, (Sig*)(uintptr_t)fn);
}

/// Native → translated with the System V convention.
template <BonkFn F, class R, class... A>
R Enter(A... args)
{
    GuestScope guest;
    SysVPut put(guest.cpu);
    (put.Put(args), ...);
    F(guest.cpu);
    return GetReturn<R>(guest.cpu);
}

/// A native-callable entry with an arbitrary scalar signature (reverse P/Invoke wrappers): EntryOf<f_x, int(void*)>::Call.
template <BonkFn F, class Sig>
struct EntryOf;
template <BonkFn F, class R, class... A>
struct EntryOf<F, R(A...)>
{
    static R Call(A... args) { return Enter<F, R, A...>(args...); }
};

// The fixed-signature entry points the IL2CPP runtime calls through generated tables.
template <BonkFn F>
void InvokerEntry(void* methodPointer, const void* method, void* obj, void** args, void* ret)
{
    Enter<F, void>(methodPointer, method, obj, args, ret);
}
template <BonkFn F>
void ModuleInitializerEntry(const void* method)
{
    Enter<F, void>(method);
}
template <BonkFn F>
void MarshalEntry(void* from, void* to)
{
    Enter<F, void>(from, to);
}
template <BonkFn F>
void MarshalCleanupEntry(void* marshaled)
{
    Enter<F, void>(marshaled);
}
template <BonkFn F>
void* CreateCcwEntry(void* obj)
{
    return Enter<F, void*>(obj);
}
} // namespace bonk
