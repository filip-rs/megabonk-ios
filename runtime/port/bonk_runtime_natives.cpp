// bonk_runtime_natives.cpp: typed bridges for native libil2cpp functions that reach translated code as pointers.
//
// Besides the code registration tables, libil2cpp fills some MethodInfo fields with its own functions: invokers for
// arrays and fully shared generics, and stubs that raise an exception for missing, ambiguous or too deeply nested
// methods. Generated code calls these fields directly, so each such function is registered with the bridge for its
// signature before any managed code runs.
#include "il2cpp-config.h"
#include "il2cpp-class-internals.h"
#include "vm/Method.h"
#include "vm/Runtime.h"
#include "bridge/bonk_abi.h"

typedef void (*BonkThunk)(BonkCpu* cpu, u64 fn);
extern "C" void bonk_register_native(u64 fn, BonkThunk thunk);
extern "C" void bonk_hooks_GenericMethod(); // runtime/il2cpp-overrides/bonk_GenericMethod.cpp

/// kind 1: InvokerMethod; 2: void(); 3: void(void*).
extern "C" void bonk_register_runtime_native(void* fn, int kind)
{
    BonkThunk thunk = kind == 1 ? &bonk::Indirect<void(void*, const void*, void*, void**, void*)>
                    : kind == 2 ? &bonk::Indirect<void()>
                    : &bonk::Indirect<void(void*)>;
    bonk_register_native((u64)(uintptr_t)fn, thunk);
}

extern "C" void bonk_register_runtime_natives()
{
    using il2cpp::vm::Method;
    using il2cpp::vm::Runtime;
    bonk_register_runtime_native((void*)Runtime::GetMissingMethodInvoker(), 1);
    bonk_register_runtime_native((void*)Runtime::GetArraySetInvoker(), 1);
    bonk_register_runtime_native((void*)Runtime::GetArrayGetInvoker(), 1);
    for (const MethodInfo* m : {Method::GetEntryPointNotFoundMethodInfo(), Method::GetAmbiguousMethodInfo()})
    {
        bonk_register_runtime_native((void*)m->methodPointer, 2);
        bonk_register_runtime_native((void*)m->virtualMethodPointer, 2);
        bonk_register_runtime_native((void*)m->invoker_method, 1);
    }
    bonk_hooks_GenericMethod();
}
