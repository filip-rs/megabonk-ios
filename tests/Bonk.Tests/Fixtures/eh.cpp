// Test fixture (our own code): functions with known unwind / exception-table shapes.
#include <cstdint>
#include <stdexcept>

struct FixtureError { int code; };

extern "C" __attribute__((noinline)) int may_throw(int x)
{
    if (x == 1) throw FixtureError{7};
    if (x == 2) throw std::runtime_error("rt");
    return x * 3;
}

extern "C" __attribute__((noinline)) int catch_typed(int x)
{
    try { return may_throw(x); }
    catch (const FixtureError &e) { return -e.code; }
    catch (...) { return -100; }
}

struct Guard { int *p; ~Guard() { ++*p; } };

extern "C" __attribute__((noinline)) int cleanup_only(int x, int *counter)
{
    Guard g{counter};
    return may_throw(x) + 1;
}

extern "C" __attribute__((noinline)) int leaf_add(int a, int b) { return a + b; }
