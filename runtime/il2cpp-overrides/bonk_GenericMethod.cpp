// Compiled in place of libil2cpp's metadata/GenericMethod.cpp: the unmodified source from the Unity installation,
// plus a function that passes the addresses of its file-local stubs to the runtime. libil2cpp stores these stubs in
// MethodInfo fields (invoker_method, methodPointer) that translated code calls, so they need typed bridges.
#include "metadata/GenericMethod.cpp"

extern "C" void bonk_register_runtime_native(void* fn, int kind); // kinds: see runtime/rehost/bonk_runtime_natives.cpp

extern "C" void bonk_hooks_GenericMethod()
{
    bonk_register_runtime_native((void*)&FullySharedGenericInvokeRedirectHasAdjustorThunk, 1);
    bonk_register_runtime_native((void*)&FullySharedGenericInvokeRedirectNoAdjustorThunk, 1);
    bonk_register_runtime_native((void*)&il2cpp::metadata::AGenericMethodWhichIsTooDeeplyNestedWasInvokedInvoker, 1);
    bonk_register_runtime_native((void*)&il2cpp::metadata::AGenericMethodWhichIsTooDeeplyNestedWasInvoked, 2);
    bonk_register_runtime_native((void*)&il2cpp::metadata::AnUnresolvedCallStubWasNotFound, 2);
    bonk_register_runtime_native((void*)&il2cpp::metadata::AnUnresolvedCallStubWasNotFoundValueType, 3);
}
