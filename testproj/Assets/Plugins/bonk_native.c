/* Native side of FeatureExercise's interop tests (compiled by IL2CPP into the player). Our own code. */
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>

typedef int (*bonk_compare_fn)(const int32_t *a, const int32_t *b);

size_t bonk_strlen(const char *s)
{
    size_t n = 0;
    while (s && s[n]) n++;
    return n;
}

int32_t bonk_abs(int32_t x) { return x < 0 ? -x : x; }

/* Insertion sort through a managed callback (reverse P/Invoke). */
void bonk_sort_ints(int32_t *items, int32_t count, bonk_compare_fn compare)
{
    for (int32_t i = 1; i < count; i++)
    {
        int32_t key = items[i], j = i - 1;
        while (j >= 0 && compare(&items[j], &key) > 0) { items[j + 1] = items[j]; j--; }
        items[j + 1] = key;
    }
}

typedef struct { int32_t a; double b; uint8_t c; } bonk_native_struct;

/* Struct by value in and out: exercises the native calling convention for aggregates. */
bonk_native_struct bonk_scale_struct(bonk_native_struct s, int32_t factor)
{
    s.a *= factor;
    s.b *= factor;
    s.c = (uint8_t)(s.c + factor);
    return s;
}

double bonk_mix(int32_t i, double d, float f, int64_t l, uint8_t b) { return i + d + f + (double)l + b; }
