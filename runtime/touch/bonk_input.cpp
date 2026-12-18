// bonk_input.cpp: a virtual keyboard for the touch controls, injected at Unity's input internal calls.
//
// Translated code reaches every engine binding through il2cpp_codegen_resolve_icall; the bridge hands each resolved
// function to bonk_input_hook (via bonk_after_resolve_icall), which swaps in the wrappers below for the keyboard
// queries and the cursor setters. A wrapper calls the engine's function and adds the virtual keys, so the game's input
// layer (whatever it builds on Input.GetKey) sees the touch controls as ordinary key presses and its own bindings
// apply unchanged. Real keyboards keep working.
//
// Keys are pressed and released by the overlay (UI thread) between frames. Their state is sampled once per Unity frame
// (Time.frameCount) on the first query of that frame, which gives GetKeyDown/GetKeyUp the same one-frame edges real
// keys have; a tap shorter than a frame still counts as down for one frame.
//
// The cursor setters tell us when the game is in mouse-look gameplay (cursor locked or hidden); the overlay only
// shows its controls then, and touches act as the mouse otherwise. On iOS the frame rate setter is adjusted too (see
// SetTargetFrameRate).
#include <atomic>
#include <climits>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <dlfcn.h>

extern "C" void* il2cpp_resolve_icall(const char* name);

namespace
{
constexpr int kKeys = 512; // UnityEngine.KeyCode: keyboard keys are below 330 (mouse buttons, then joysticks above)

using KeyFn = bool (*)(int32_t);
using BoolFn = bool (*)();
using IntFn = int32_t (*)();
using SetLockFn = void (*)(int32_t);
using SetVisibleFn = void (*)(bool);

KeyFn g_getKey, g_getKeyDown, g_getKeyUp;
BoolFn g_anyKey;
SetLockFn g_setLockState;
SetVisibleFn g_setVisible;
IntFn g_frameCount;
bool g_frameCountResolved;

// Written by the overlay.
std::atomic<bool> g_held[kKeys];
std::atomic<uint32_t> g_presses[kKeys];

// Sampled once per frame on the thread that queries input (Unity's main thread).
struct KeyState
{
    uint32_t seenPresses = 0;
    bool down = false;
    int32_t downFrame = INT_MIN, upFrame = INT_MIN;
};
KeyState g_state[kKeys];
int32_t g_frame = INT_MIN;
int g_downCount = 0;
std::atomic<bool> g_dirty{true}; // something may have changed since the last sample

std::atomic<int32_t> g_lockState{0}; // CursorLockMode: 0 None, 1 Locked, 2 Confined
std::atomic<bool> g_cursorVisible{true};
bool g_log, g_logIcalls; // BONK_INPUT_LOG, BONK_INPUT_LOG_ICALLS
int g_testKey = -1; // BONK_INPUT_TEST_HOLD=<KeyCode>: hold this key during gameplay (re-host testing without a phone)

void Log(const char* fmt, int a, int b)
{
    if (!g_log) return;
    std::fprintf(stderr, "[bonk] ");
    std::fprintf(stderr, fmt, a, b);
    std::fprintf(stderr, "\n");
}

int32_t Frame()
{
    if (!g_frameCountResolved)
    {
        g_frameCountResolved = true;
        g_frameCount = (IntFn)il2cpp_resolve_icall("UnityEngine.Time::get_frameCount()");
        if (!g_frameCount) std::fprintf(stderr, "[bonk] touch controls: Time.frameCount is not available; key edges follow queries\n");
    }
    return g_frameCount ? g_frameCount() : 0;
}

bool Gameplay() { return g_lockState.load(std::memory_order_relaxed) == 1 || !g_cursorVisible.load(std::memory_order_relaxed); }

void Sample()
{
    int32_t frame = Frame();
    if (frame == g_frame && g_frameCount) return;
    g_frame = frame;
    if (g_testKey >= 0)
    {
        bool hold = Gameplay();
        if (g_held[g_testKey].exchange(hold, std::memory_order_relaxed) != hold) g_dirty = true;
    }
    if (!g_dirty.exchange(false) && g_downCount == 0) return;
    for (int k = 0; k < kKeys; k++)
    {
        KeyState& s = g_state[k];
        uint32_t presses = g_presses[k].load(std::memory_order_acquire);
        bool tapped = presses != s.seenPresses;
        s.seenPresses = presses;
        bool want = g_held[k].load(std::memory_order_relaxed) || tapped;
        if (want && !s.down)
        {
            s.down = true;
            s.downFrame = frame;
            g_downCount++;
            Log("virtual key %d down (frame %d)", k, frame);
        }
        else if (!want && s.down)
        {
            s.down = false;
            s.upFrame = frame;
            g_downCount--;
            Log("virtual key %d up (frame %d)", k, frame);
        }
        // A tap's release is seen on the next frame; keep sampling until everything is up again.
        if (tapped && !g_held[k].load(std::memory_order_relaxed)) g_dirty = true;
    }
}

bool InRange(int32_t key) { return key >= 0 && key < kKeys; }

// BONK_INPUT_LOG_QUERIES: which keys the game asks about (and how often the answer is yes), every 300 frames.
bool g_logQueries;
uint32_t g_queries[3][kKeys], g_yes[3][kKeys];
int32_t g_reportFrame = 0;

bool Count(int kind, int32_t key, bool result)
{
    if (!g_logQueries || !InRange(key)) return result;
    g_queries[kind][key]++;
    if (result) g_yes[kind][key]++;
    if (g_frame - g_reportFrame >= 300)
    {
        g_reportFrame = g_frame;
        static const char* kinds[] = {"GetKey", "GetKeyDown", "GetKeyUp"};
        for (int k2 = 0; k2 < 3; k2++)
        {
            std::fprintf(stderr, "[bonk] frame %d %s:", g_frame, kinds[k2]);
            for (int i = 0; i < kKeys; i++)
                if (g_queries[k2][i]) std::fprintf(stderr, " %d=%u/%u", i, g_yes[k2][i], g_queries[k2][i]);
            std::fprintf(stderr, "\n");
        }
        std::memset(g_queries, 0, sizeof g_queries);
        std::memset(g_yes, 0, sizeof g_yes);
    }
    return result;
}

bool GetKey(int32_t key)
{
    bool real = g_getKey && g_getKey(key);
    Sample();
    return Count(0, key, real || (InRange(key) && g_state[key].down));
}

bool GetKeyDown(int32_t key)
{
    bool real = g_getKeyDown && g_getKeyDown(key);
    Sample();
    return Count(1, key, real || (InRange(key) && g_state[key].downFrame == g_frame && g_state[key].down));
}

bool GetKeyUp(int32_t key)
{
    bool real = g_getKeyUp && g_getKeyUp(key);
    Sample();
    return Count(2, key, real || (InRange(key) && g_state[key].upFrame == g_frame && !g_state[key].down));
}

bool AnyKey()
{
    bool real = g_anyKey && g_anyKey();
    Sample();
    return real || g_downCount > 0;
}

void SetLockState(int32_t mode)
{
    if (g_lockState.exchange(mode, std::memory_order_relaxed) != mode) Log("cursor lock state %d (visible %d)", mode, g_cursorVisible.load());
    if (g_setLockState) g_setLockState(mode);
}

void SetVisible(bool visible)
{
    if (g_cursorVisible.exchange(visible, std::memory_order_relaxed) != visible) Log("cursor visible %d (lock state %d)", visible, g_lockState.load());
    if (g_setVisible) g_setVisible(visible);
}

// BONK_INPUT_TEST_FOCUS: report the app as focused (re-host on a display without a window manager never gets focus).
BoolFn g_isFocused;
bool g_forceFocus;
bool IsFocused() { return g_forceFocus || (g_isFocused && g_isFocused()); }

// iOS: Application.targetFrameRate -1 means "as fast as vsync allows" on the desktop the game was made for, but 30 fps
// on iOS. Restore the desktop meaning (60 fps), also when the game never gets to set it.
using SetIntFn = void (*)(int32_t);
SetIntFn g_setTargetFrameRate;
std::atomic<bool> g_frameRateSet{false};
[[maybe_unused]] constexpr int32_t kMobileFrameRate = 60;
void SetTargetFrameRate(int32_t fps)
{
    g_frameRateSet = true;
#if defined(__APPLE__)
    if (fps <= 0) fps = kMobileFrameRate;
#endif
    if (g_setTargetFrameRate) g_setTargetFrameRate(fps);
}

struct Hook
{
    const char* name;
    void** original;
    void* wrapper;
};
const Hook kHooks[] = {
    {"UnityEngine.Input::GetKeyInt(UnityEngine.KeyCode)", (void**)&g_getKey, (void*)&GetKey},
    {"UnityEngine.Input::GetKeyDownInt(UnityEngine.KeyCode)", (void**)&g_getKeyDown, (void*)&GetKeyDown},
    {"UnityEngine.Input::GetKeyUpInt(UnityEngine.KeyCode)", (void**)&g_getKeyUp, (void*)&GetKeyUp},
    {"UnityEngine.Input::get_anyKey()", (void**)&g_anyKey, (void*)&AnyKey},
    {"UnityEngine.Cursor::set_lockState(UnityEngine.CursorLockMode)", (void**)&g_setLockState, (void*)&SetLockState},
    {"UnityEngine.Cursor::set_visible(System.Boolean)", (void**)&g_setVisible, (void*)&SetVisible},
    {"UnityEngine.Application::get_isFocused()", (void**)&g_isFocused, (void*)&IsFocused},
    {"UnityEngine.Application::set_targetFrameRate(System.Int32)", (void**)&g_setTargetFrameRate, (void*)&SetTargetFrameRate},
};

__attribute__((constructor)) void Init()
{
    g_log = std::getenv("BONK_INPUT_LOG") != nullptr;
    g_logQueries = std::getenv("BONK_INPUT_LOG_QUERIES") != nullptr;
    g_forceFocus = std::getenv("BONK_INPUT_TEST_FOCUS") != nullptr;
    g_logIcalls = std::getenv("BONK_INPUT_LOG_ICALLS") != nullptr;
    if (const char* k = std::getenv("BONK_INPUT_TEST_HOLD"))
    {
        g_testKey = std::atoi(k);
        if (!InRange(g_testKey)) g_testKey = -1;
        g_log = true;
    }
}
} // namespace

/// Called with every resolved internal call; returns the function translated code should call instead.
extern "C" uint64_t bonk_input_hook(const char* name, uint64_t fn)
{
    if (g_logIcalls)
    {
        Dl_info di{};
        dladdr((void*)fn, &di);
        std::fprintf(stderr, "[bonk] icall %s -> %s+0x%llx\n", name, di.dli_fname ? di.dli_fname : "?",
                     (unsigned long long)(fn - (uint64_t)di.dli_fbase));
    }
    for (const Hook& h : kHooks)
        if (std::strcmp(name, h.name) == 0)
        {
            *h.original = (void*)fn;
            return (uint64_t)h.wrapper;
        }
    return fn;
}

/// Presses or releases a virtual key (UnityEngine.KeyCode). Any thread.
extern "C" void bonk_input_set_key(int key, bool down)
{
    if (!InRange(key)) return;
    if (down) g_presses[key].fetch_add(1, std::memory_order_release);
    g_held[key].store(down, std::memory_order_release);
    g_dirty = true;
}

/// Releases every virtual key.
extern "C" void bonk_input_release_all()
{
    for (int k = 0; k < kKeys; k++) g_held[k].store(false, std::memory_order_release);
    g_dirty = true;
}

/// True while the game is in mouse-look gameplay: it locked or hid the cursor.
extern "C" bool bonk_input_gameplay() { return Gameplay(); }

/// Sets the mobile frame rate if the game has not set one yet (Unity's main thread, after the engine started).
extern "C" void bonk_input_default_frame_rate()
{
#if defined(__APPLE__)
    if (g_frameRateSet) return;
    auto set = (SetIntFn)il2cpp_resolve_icall("UnityEngine.Application::set_targetFrameRate(System.Int32)");
    if (!set) return;
    set(kMobileFrameRate);
    std::fprintf(stderr, "[bonk] target frame rate %d\n", kMobileFrameRate);
#endif
}
