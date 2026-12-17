// Compiled in place of libil2cpp's il2cpp-api.cpp: the unmodified source from the Unity installation, with some API
// functions renamed so the exported versions can cope with engine callbacks this game's managed assemblies (built
// for another platform) do not have.
//
// The player looks up [RequiredByNativeCode] methods of its own platform's engine assemblies at startup. One that is
// missing is reported ("Unable to find method ...") and kept as NULL, and the player may still call it, e.g. the iOS
// player calls AudioSettings.Mobile.InvokeOnMuteStateChanged from -[UnityAppController startUnity:]:
//   - il2cpp_class_get_method_from_name: a missing callback on an existing class resolves to a stand-in method
//     (runtime/port/bonk_runtime_natives.cpp) that does nothing and returns a default value;
//   - the method API functions the player uses accept NULL (the class itself is missing from the game's build) and
//     answer as for a static method without parameters that returns nothing; invoking it does nothing.
#define il2cpp_class_get_method_from_name bonk_original_il2cpp_class_get_method_from_name
#define il2cpp_runtime_invoke bonk_original_il2cpp_runtime_invoke
#define il2cpp_runtime_invoke_convert_args bonk_original_il2cpp_runtime_invoke_convert_args
#define il2cpp_method_get_class bonk_original_il2cpp_method_get_class
#define il2cpp_method_get_name bonk_original_il2cpp_method_get_name
#define il2cpp_method_get_object bonk_original_il2cpp_method_get_object
#define il2cpp_method_get_param bonk_original_il2cpp_method_get_param
#define il2cpp_method_get_param_count bonk_original_il2cpp_method_get_param_count
#define il2cpp_method_get_return_type bonk_original_il2cpp_method_get_return_type
#define il2cpp_method_has_attribute bonk_original_il2cpp_method_has_attribute
#define il2cpp_method_is_generic bonk_original_il2cpp_method_is_generic
#define il2cpp_method_is_inflated bonk_original_il2cpp_method_is_inflated
#define il2cpp_method_is_instance bonk_original_il2cpp_method_is_instance
#include "il2cpp-api.cpp"
#undef il2cpp_class_get_method_from_name
#undef il2cpp_runtime_invoke
#undef il2cpp_runtime_invoke_convert_args
#undef il2cpp_method_get_class
#undef il2cpp_method_get_name
#undef il2cpp_method_get_object
#undef il2cpp_method_get_param
#undef il2cpp_method_get_param_count
#undef il2cpp_method_get_return_type
#undef il2cpp_method_has_attribute
#undef il2cpp_method_is_generic
#undef il2cpp_method_is_inflated
#undef il2cpp_method_is_instance

#include <cstdio>

extern "C" const MethodInfo* bonk_platform_callback(Il2CppClass* klass, const char* name, int argsCount);

namespace
{
void LogMissingInvoke()
{
    static bool logged = false;
    if (logged) return;
    logged = true;
    std::fprintf(stderr, "[bonk] the player invoked an engine callback missing from this game's assemblies; it does nothing\n");
}
}

extern "C" IL2CPP_EXPORT const MethodInfo* il2cpp_class_get_method_from_name(Il2CppClass* klass, const char* name, int argsCount)
{
    const MethodInfo* method = klass ? bonk_original_il2cpp_class_get_method_from_name(klass, name, argsCount) : NULL;
    return method ? method : bonk_platform_callback(klass, name, argsCount);
}

extern "C" IL2CPP_EXPORT Il2CppObject* il2cpp_runtime_invoke(const MethodInfo* method, void* obj, void** params, Il2CppException** exc)
{
    if (method) return bonk_original_il2cpp_runtime_invoke(method, obj, params, exc);
    LogMissingInvoke();
    if (exc) *exc = NULL;
    return NULL;
}

extern "C" IL2CPP_EXPORT Il2CppObject* il2cpp_runtime_invoke_convert_args(const MethodInfo* method, void* obj, Il2CppObject** params, int paramCount,
                                                                         Il2CppException** exc)
{
    if (method) return bonk_original_il2cpp_runtime_invoke_convert_args(method, obj, params, paramCount, exc);
    LogMissingInvoke();
    if (exc) *exc = NULL;
    return NULL;
}

extern "C" IL2CPP_EXPORT Il2CppClass* il2cpp_method_get_class(const MethodInfo* method)
{
    return method ? bonk_original_il2cpp_method_get_class(method) : NULL;
}

extern "C" IL2CPP_EXPORT const char* il2cpp_method_get_name(const MethodInfo* method)
{
    return method ? bonk_original_il2cpp_method_get_name(method) : "";
}

extern "C" IL2CPP_EXPORT Il2CppReflectionMethod* il2cpp_method_get_object(const MethodInfo* method, Il2CppClass* refclass)
{
    return method ? bonk_original_il2cpp_method_get_object(method, refclass) : NULL;
}

extern "C" IL2CPP_EXPORT const Il2CppType* il2cpp_method_get_param(const MethodInfo* method, uint32_t index)
{
    return method ? bonk_original_il2cpp_method_get_param(method, index) : NULL;
}

extern "C" IL2CPP_EXPORT uint32_t il2cpp_method_get_param_count(const MethodInfo* method)
{
    return method ? bonk_original_il2cpp_method_get_param_count(method) : 0;
}

extern "C" IL2CPP_EXPORT const Il2CppType* il2cpp_method_get_return_type(const MethodInfo* method)
{
    return method ? bonk_original_il2cpp_method_get_return_type(method) : &il2cpp_defaults.void_class->byval_arg;
}

extern "C" IL2CPP_EXPORT bool il2cpp_method_has_attribute(const MethodInfo* method, Il2CppClass* attr_class)
{
    return method ? bonk_original_il2cpp_method_has_attribute(method, attr_class) : false;
}

extern "C" IL2CPP_EXPORT bool il2cpp_method_is_generic(const MethodInfo* method)
{
    return method ? bonk_original_il2cpp_method_is_generic(method) : false;
}

extern "C" IL2CPP_EXPORT bool il2cpp_method_is_inflated(const MethodInfo* method)
{
    return method ? bonk_original_il2cpp_method_is_inflated(method) : false;
}

extern "C" IL2CPP_EXPORT bool il2cpp_method_is_instance(const MethodInfo* method)
{
    return method ? bonk_original_il2cpp_method_is_instance(method) : false;
}
