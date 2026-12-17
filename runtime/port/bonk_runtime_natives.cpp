// bonk_runtime_natives.cpp: typed bridges for native libil2cpp functions that reach translated code as pointers.
//
// Besides the code registration tables, libil2cpp fills some MethodInfo fields with its own functions: invokers for
// arrays and fully shared generics, and stubs that raise an exception for missing, ambiguous or too deeply nested
// methods. Generated code calls these fields directly, so each such function is registered with the bridge for its
// signature before any managed code runs.
#include "il2cpp-config.h"
#include "il2cpp-class-internals.h"
#include "vm/Class.h"
#include "vm/Method.h"
#include "vm/Runtime.h"
#include "bridge/bonk_abi.h"
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <unordered_map>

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

// ---------------------------------------------------------------------------------------------------------------
// Engine callbacks missing from the game's managed assemblies (see src/Bonk.Cli/PlatformCallbacks.cs)
// ---------------------------------------------------------------------------------------------------------------
struct BonkEngineCallback
{
    const char* type;   // "UnityEngine.AudioSettings/Mobile"
    const char* method; // "InvokeOnMuteStateChanged"
    int parameterCount;
    char ret; // 'v' void, 'b' bool, 'i' int32, 'l' int64, 'f' float, 'd' double, 'o' reference
};
extern "C" const BonkEngineCallback bonk_engine_callbacks[]; // generated
extern "C" const u64 bonk_engine_callback_count;

namespace
{
std::string ClassFullName(Il2CppClass* klass)
{
    std::string name = klass->name;
    if (klass->declaringType) return ClassFullName(klass->declaringType) + "/" + name;
    return klass->namespaze && *klass->namespaze ? std::string(klass->namespaze) + "." + name : name;
}

/// The stand-in's body: no side effects, and a zero/false/null result.
void DefaultInvoker(Il2CppMethodPointer, const MethodInfo* method, void*, void**, void* ret)
{
    if (!ret || method->return_type->type == IL2CPP_TYPE_VOID) return;
    il2cpp::vm::Class::Init(il2cpp::vm::Class::FromIl2CppType(method->return_type));
    Il2CppClass* k = il2cpp::vm::Class::FromIl2CppType(method->return_type);
    std::memset(ret, 0, method->return_type->valuetype ? k->instance_size - sizeof(Il2CppObject) : sizeof(void*));
}

void DefaultMethod() {}

const Il2CppType* ReturnType(char kind)
{
    switch (kind)
    {
        case 'v': return &il2cpp_defaults.void_class->byval_arg;
        case 'b': return &il2cpp_defaults.boolean_class->byval_arg;
        case 'i': return &il2cpp_defaults.int32_class->byval_arg;
        case 'l': return &il2cpp_defaults.int64_class->byval_arg;
        case 'f': return &il2cpp_defaults.single_class->byval_arg;
        case 'd': return &il2cpp_defaults.double_class->byval_arg;
        default: return &il2cpp_defaults.object_class->byval_arg;
    }
}

std::mutex g_callbackMu;
std::unordered_map<std::string, MethodInfo*> g_callbackMethods;
} // namespace

extern "C" const MethodInfo* bonk_platform_callback(Il2CppClass* klass, const char* name, int argsCount)
{
    if (!klass || !name) return nullptr;
    std::string type = ClassFullName(klass);
    for (u64 i = 0; i < bonk_engine_callback_count; i++)
    {
        const BonkEngineCallback& c = bonk_engine_callbacks[i];
        if (type != c.type || std::strcmp(name, c.method) != 0 || (argsCount >= 0 && argsCount != c.parameterCount)) continue;
        std::lock_guard<std::mutex> lock(g_callbackMu);
        MethodInfo*& m = g_callbackMethods[type + "::" + name];
        if (!m)
        {
            m = (MethodInfo*)std::calloc(1, sizeof(MethodInfo));
            m->methodPointer = (Il2CppMethodPointer)&DefaultMethod;
            m->virtualMethodPointer = m->methodPointer;
            m->invoker_method = &DefaultInvoker;
            m->name = c.method;
            m->klass = klass;
            m->return_type = ReturnType(c.ret);
            m->parameters = c.parameterCount ? (const Il2CppType**)std::calloc(c.parameterCount, sizeof(Il2CppType*)) : nullptr;
            for (int p = 0; p < c.parameterCount; p++) m->parameters[p] = &il2cpp_defaults.object_class->byval_arg;
            m->parameters_count = (uint8_t)c.parameterCount;
            m->flags = METHOD_ATTRIBUTE_STATIC | METHOD_ATTRIBUTE_PUBLIC;
            m->slot = kInvalidIl2CppMethodSlot;
            std::fprintf(stderr, "[bonk] engine callback %s::%s is not in this game's assemblies; it does nothing and returns a default\n",
                         type.c_str(), name);
        }
        return m;
    }
    return nullptr;
}
