// Compiled in place of libil2cpp's il2cpp-api.cpp: the unmodified source from the Unity installation, with two API
// functions renamed so the exported versions can handle engine callbacks this game's managed assemblies (built for
// another platform) do not have:
//   - il2cpp_class_get_method_from_name: a missing callback on an existing class resolves to a stand-in method
//     (runtime/port/bonk_runtime_natives.cpp) that does nothing and returns a default value;
//   - il2cpp_runtime_invoke: invoking a method the player never found (NULL, e.g. on a class the game's build
//     stripped) returns NULL instead of crashing.
#define il2cpp_class_get_method_from_name bonk_il2cpp_class_get_method_from_name_original
#define il2cpp_runtime_invoke bonk_il2cpp_runtime_invoke_original
#include "il2cpp-api.cpp"
#undef il2cpp_class_get_method_from_name
#undef il2cpp_runtime_invoke

#include <cstdio>

extern "C" const MethodInfo* bonk_platform_callback(Il2CppClass* klass, const char* name, int argsCount);

extern "C" IL2CPP_EXPORT const MethodInfo* il2cpp_class_get_method_from_name(Il2CppClass* klass, const char* name, int argsCount)
{
    const MethodInfo* method = bonk_il2cpp_class_get_method_from_name_original(klass, name, argsCount);
    return method ? method : bonk_platform_callback(klass, name, argsCount);
}

extern "C" IL2CPP_EXPORT Il2CppObject* il2cpp_runtime_invoke(const MethodInfo* method, void* obj, void** params, Il2CppException** exc)
{
    if (method == NULL)
    {
        static bool logged = false;
        if (!logged)
        {
            logged = true;
            std::fprintf(stderr, "[bonk] the player invoked a managed method it could not find (missing from this game's assemblies); ignored\n");
        }
        if (exc) *exc = NULL;
        return NULL;
    }
    return bonk_il2cpp_runtime_invoke_original(method, obj, params, exc);
}
