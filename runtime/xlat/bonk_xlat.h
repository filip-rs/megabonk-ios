// bonk_xlat.h: support code for C++ translated from x86-64 by bonkport.
//
// Every helper defines its x86 semantics explicitly (no reliance on the host CPU behaving like x86), so the same
// translated source gives identical results on x86-64 (tests, loopback) and arm64 (iOS).
//
// Build translated code with: -std=c++20 -O2 -fno-strict-aliasing -fwrapv -ffp-contract=off -fno-math-errno
//   -ffp-contract=off: x86 code has no FMA, so contracting a*b+c would change results.
//   -fwrapv:           integer arithmetic wraps like x86.
#pragma once
#include <stdint.h>

typedef uint8_t u8;
typedef uint16_t u16;
typedef uint32_t u32;
typedef uint64_t u64;
typedef int8_t i8;
typedef int16_t i16;
typedef int32_t i32;
typedef int64_t i64;
typedef unsigned __int128 u128;
typedef __int128 i128;

typedef u32 u32x4 __attribute__((vector_size(16)));
typedef i32 i32x4 __attribute__((vector_size(16)));
typedef u64 u64x2 __attribute__((vector_size(16)));
typedef i64 i64x2 __attribute__((vector_size(16)));
typedef u16 u16x8 __attribute__((vector_size(16)));
typedef i16 i16x8 __attribute__((vector_size(16)));
typedef u8 u8x16 __attribute__((vector_size(16)));
typedef i8 i8x16 __attribute__((vector_size(16)));
typedef float f32x4 __attribute__((vector_size(16)));
typedef double f64x2 __attribute__((vector_size(16)));

#define BONK_BC(T, v) __builtin_bit_cast(T, (v))
#define BONK_INLINE static inline __attribute__((always_inline))

// ---------------------------------------------------------------------------------------------------------------
// Guest CPU state. Translated functions keep registers in locals and only use this struct at boundaries:
// arguments and the stack pointer are stored before a call, return values loaded after it.
// GPR order is the x86 encoding order: rax rcx rdx rbx rsp rbp rsi rdi r8..r15.
// ---------------------------------------------------------------------------------------------------------------
struct alignas(16) BonkCpu
{
    u64 gpr[16];
    u64 rflags;   // only used by test builds (flags at entry/exit)
    u64 target;   // indirect tail-jump target for bonk_jump (keeps every translated function's signature identical)
    u32x4 xmm[16];
};
static_assert(sizeof(BonkCpu) == 16 * 8 + 16 + 16 * 16, "BonkCpu layout");

typedef void (*BonkFn)(BonkCpu*);

// Flag bit positions in rflags (AF is not modelled: no translated code reads it).
enum { BONK_CF = 0, BONK_PF = 2, BONK_ZF = 6, BONK_SF = 7, BONK_OF = 11 };

BONK_INLINE u64 bonk_pack_flags(bool cf, bool pf, bool zf, bool sf, bool of)
{
    return ((u64)cf << BONK_CF) | ((u64)pf << BONK_PF) | ((u64)zf << BONK_ZF) | ((u64)sf << BONK_SF) | ((u64)of << BONK_OF);
}

// PF: set when the low byte of the result has an even number of 1 bits.
BONK_INLINE bool bonk_pf(u64 r) { return !__builtin_parity((unsigned)(r & 0xff)); }

// ---------------------------------------------------------------------------------------------------------------
// Memory. Guest pointers are host pointers (identity model); x86 allows unaligned access, so go through memcpy.
// ---------------------------------------------------------------------------------------------------------------
BONK_INLINE u8 ld8(u64 a) { u8 v; __builtin_memcpy(&v, (const void*)a, 1); return v; }
BONK_INLINE u16 ld16(u64 a) { u16 v; __builtin_memcpy(&v, (const void*)a, 2); return v; }
BONK_INLINE u32 ld32(u64 a) { u32 v; __builtin_memcpy(&v, (const void*)a, 4); return v; }
BONK_INLINE u64 ld64(u64 a) { u64 v; __builtin_memcpy(&v, (const void*)a, 8); return v; }
BONK_INLINE u32x4 ld128(u64 a) { u32x4 v; __builtin_memcpy(&v, (const void*)a, 16); return v; }
BONK_INLINE void st8(u64 a, u8 v) { __builtin_memcpy((void*)a, &v, 1); }
BONK_INLINE void st16(u64 a, u16 v) { __builtin_memcpy((void*)a, &v, 2); }
BONK_INLINE void st32(u64 a, u32 v) { __builtin_memcpy((void*)a, &v, 4); }
BONK_INLINE void st64(u64 a, u64 v) { __builtin_memcpy((void*)a, &v, 8); }
BONK_INLINE void st128(u64 a, u32x4 v) { __builtin_memcpy((void*)a, &v, 16); }

// rep movsq with DF=0 (the ABI guarantees DF is clear).
BONK_INLINE void bonk_rep_movsq(u64& rdi, u64& rsi, u64& rcx)
{
    for (; rcx != 0; rcx--, rdi += 8, rsi += 8) st64(rdi, ld64(rsi));
}

// ---------------------------------------------------------------------------------------------------------------
// Integer helpers
// ---------------------------------------------------------------------------------------------------------------

// Shift/rotate flag helpers take the masked count c (1..31 for <=32-bit operands, 1..63 for 64-bit).
// Last bit shifted out by shl of an n-bit value a (zero-extended) by c.
BONK_INLINE bool bonk_shl_cf(u64 a, unsigned n, unsigned c) { return c <= n ? ((n == 64 ? a >> (64 - c) : (a << c) >> n) & 1) : 0; }
BONK_INLINE bool bonk_shr_cf(u64 a, unsigned c) { return c <= 64 ? (a >> (c - 1)) & 1 : 0; }
BONK_INLINE bool bonk_sar_cf(i64 sa, unsigned c) { return (sa >> (c > 63 ? 63 : c - 1)) & 1; }

BONK_INLINE u8 bonk_rol8(u8 a, unsigned c) { c &= 7; return (u8)((a << c) | (a >> ((8 - c) & 7))); }
BONK_INLINE u16 bonk_rol16(u16 a, unsigned c) { c &= 15; return (u16)((a << c) | (a >> ((16 - c) & 15))); }
BONK_INLINE u32 bonk_rol32(u32 a, unsigned c) { c &= 31; return (a << c) | (a >> ((32 - c) & 31)); }
BONK_INLINE u64 bonk_rol64(u64 a, unsigned c) { c &= 63; return (a << c) | (a >> ((64 - c) & 63)); }
BONK_INLINE u8 bonk_ror8(u8 a, unsigned c) { c &= 7; return (u8)((a >> c) | (a << ((8 - c) & 7))); }
BONK_INLINE u16 bonk_ror16(u16 a, unsigned c) { c &= 15; return (u16)((a >> c) | (a << ((16 - c) & 15))); }
BONK_INLINE u32 bonk_ror32(u32 a, unsigned c) { c &= 31; return (a >> c) | (a << ((32 - c) & 31)); }
BONK_INLINE u64 bonk_ror64(u64 a, unsigned c) { c &= 63; return (a >> c) | (a << ((64 - c) & 63)); }

BONK_INLINE u16 bonk_bswap16(u16 a) { return __builtin_bswap16(a); }
BONK_INLINE u32 bonk_bswap32(u32 a) { return __builtin_bswap32(a); }
BONK_INLINE u64 bonk_bswap64(u64 a) { return __builtin_bswap64(a); }

// Division: a #DE on x86 (divide by zero or quotient overflow) becomes a trap, like the SIGFPE it would raise.
#define BONK_DE() __builtin_trap()

BONK_INLINE void bonk_div8(u64& rax, u8 d)
{
    u16 n = (u16)rax;
    if (d == 0 || n / d > 0xff) BONK_DE();
    rax = (rax & ~0xffffull) | ((u64)(u8)(n % d) << 8) | (u8)(n / d);
}
BONK_INLINE void bonk_div16(u64& rax, u64& rdx, u16 d)
{
    u32 n = ((u32)(u16)rdx << 16) | (u16)rax;
    if (d == 0 || n / d > 0xffff) BONK_DE();
    rax = (rax & ~0xffffull) | (u16)(n / d);
    rdx = (rdx & ~0xffffull) | (u16)(n % d);
}
BONK_INLINE void bonk_div32(u64& rax, u64& rdx, u32 d)
{
    u64 n = ((u64)(u32)rdx << 32) | (u32)rax;
    if (d == 0 || n / d > 0xffffffffull) BONK_DE();
    rax = (u32)(n / d);
    rdx = (u32)(n % d);
}
BONK_INLINE void bonk_div64(u64& rax, u64& rdx, u64 d)
{
    if (d == 0 || rdx >= d) BONK_DE();
    if (rdx == 0) { u64 n = rax; rax = n / d; rdx = n % d; return; }
    u128 n = ((u128)rdx << 64) | rax;
    rax = (u64)(n / d);
    rdx = (u64)(n % d);
}
BONK_INLINE void bonk_idiv8(u64& rax, u8 dd)
{
    i16 n = (i16)(u16)rax;
    i8 d = (i8)dd;
    if (d == 0) BONK_DE();
    i32 q = (i32)n / d, r = (i32)n % d;
    if (q > 127 || q < -128) BONK_DE();
    rax = (rax & ~0xffffull) | ((u64)(u8)r << 8) | (u8)q;
}
BONK_INLINE void bonk_idiv16(u64& rax, u64& rdx, u16 dd)
{
    i32 n = (i32)(((u32)(u16)rdx << 16) | (u16)rax);
    i16 d = (i16)dd;
    if (d == 0) BONK_DE();
    i64 q = (i64)n / d, r = (i64)n % d;
    if (q > 32767 || q < -32768) BONK_DE();
    rax = (rax & ~0xffffull) | (u16)q;
    rdx = (rdx & ~0xffffull) | (u16)r;
}
BONK_INLINE void bonk_idiv32(u64& rax, u64& rdx, u32 dd)
{
    i64 n = (i64)(((u64)(u32)rdx << 32) | (u32)rax);
    i32 d = (i32)dd;
    if (d == 0) BONK_DE();
    if (d == -1)
    {
        if (n == INT64_MIN || -n > INT32_MAX || -n < INT32_MIN) BONK_DE();
        rax = (u32)(i32)-n;
        rdx = 0;
        return;
    }
    i64 q = n / d, r = n % d;
    if (q > INT32_MAX || q < INT32_MIN) BONK_DE();
    rax = (u32)(i32)q;
    rdx = (u32)(i32)r;
}
BONK_INLINE void bonk_idiv64(u64& rax, u64& rdx, u64 dd)
{
    i64 d = (i64)dd;
    if (d == 0) BONK_DE();
    if ((i64)rdx == ((i64)rax >> 63))
    {
        i64 n = (i64)rax;
        if (d == -1) { if (n == INT64_MIN) BONK_DE(); rax = (u64)-n; rdx = 0; return; }
        rax = (u64)(n / d);
        rdx = (u64)(n % d);
        return;
    }
    i128 n = (i128)(((u128)rdx << 64) | rax);
    if (d == -1) BONK_DE(); // |n| > INT64_MAX here, so -n cannot fit
    i128 q = n / d, r = n % d;
    if (q > (i128)INT64_MAX || q < (i128)INT64_MIN) BONK_DE();
    rax = (u64)(i64)q;
    rdx = (u64)(i64)r;
}

// ---------------------------------------------------------------------------------------------------------------
// SSE helpers
// ---------------------------------------------------------------------------------------------------------------
BONK_INLINE float f32(u32 x) { return BONK_BC(float, x); }
BONK_INLINE double f64(u64 x) { return BONK_BC(double, x); }
BONK_INLINE u32 b32(float x) { return BONK_BC(u32, x); }
BONK_INLINE u64 b64(double x) { return BONK_BC(u64, x); }

BONK_INLINE u64 lo64(u32x4 v) { return BONK_BC(u64x2, v)[0]; }
BONK_INLINE u64 hi64(u32x4 v) { return BONK_BC(u64x2, v)[1]; }
BONK_INLINE u32x4 set_lo64(u32x4 v, u64 x) { u64x2 t = BONK_BC(u64x2, v); t[0] = x; return BONK_BC(u32x4, t); }
BONK_INLINE u32x4 set_hi64(u32x4 v, u64 x) { u64x2 t = BONK_BC(u64x2, v); t[1] = x; return BONK_BC(u32x4, t); }
BONK_INLINE u32x4 mk64(u64 lo, u64 hi) { u64x2 t = {lo, hi}; return BONK_BC(u32x4, t); }
BONK_INLINE u32x4 mk32(u32 x) { u32x4 t = {x, 0, 0, 0}; return t; }

// NaN results. x86 returns the first NaN operand (quieted), else the second, else the "real indefinite" negative
// default NaN 0xffc00000. C++ does not specify NaN payloads (the compiler may commute a+b, and arm64's default NaN
// is positive), so arithmetic results go through bonk_fix*: exact x86 NaNs with -DBONK_EXACT_NAN, a plain bit
// cast otherwise (no cost). Only code that inspects NaN bit patterns can tell the difference.
BONK_INLINE u32 bonk_nan32(u32 a, u32 b)
{
    if ((a & 0x7f800000u) == 0x7f800000u && (a & 0x7fffffu)) return a | 0x400000u;
    if ((b & 0x7f800000u) == 0x7f800000u && (b & 0x7fffffu)) return b | 0x400000u;
    return 0xffc00000u;
}
BONK_INLINE u64 bonk_nan64(u64 a, u64 b)
{
    if ((a & 0x7ff0000000000000ull) == 0x7ff0000000000000ull && (a & 0xfffffffffffffull)) return a | 0x8000000000000ull;
    if ((b & 0x7ff0000000000000ull) == 0x7ff0000000000000ull && (b & 0xfffffffffffffull)) return b | 0x8000000000000ull;
    return 0xfff8000000000000ull;
}
BONK_INLINE u32 bonk_fix32(float r, u32 a, u32 b)
{
#ifdef BONK_EXACT_NAN
    if (__builtin_expect(r != r, 0)) return bonk_nan32(a, b);
#endif
    return b32(r);
}
BONK_INLINE u64 bonk_fix64(double r, u64 a, u64 b)
{
#ifdef BONK_EXACT_NAN
    if (__builtin_expect(r != r, 0)) return bonk_nan64(a, b);
#endif
    return b64(r);
}
BONK_INLINE u32x4 bonk_fixps(f32x4 r, u32x4 a, u32x4 b)
{
    u32x4 out = BONK_BC(u32x4, r);
#ifdef BONK_EXACT_NAN
    for (int i = 0; i < 4; i++) out[i] = bonk_fix32(r[i], a[i], b[i]);
#endif
    return out;
}
BONK_INLINE u32x4 bonk_fixpd(f64x2 r, u32x4 a, u32x4 b)
{
    u64x2 out = BONK_BC(u64x2, r);
#ifdef BONK_EXACT_NAN
    u64x2 x = BONK_BC(u64x2, a), y = BONK_BC(u64x2, b);
    for (int i = 0; i < 2; i++) out[i] = bonk_fix64(r[i], x[i], y[i]);
#endif
    return BONK_BC(u32x4, out);
}

// minss/maxss: x86 returns the SECOND operand when the comparison is false (NaN, or equal values like ±0).
BONK_INLINE u32 bonk_min32(u32 a, u32 b) { return f32(a) < f32(b) ? a : b; }
BONK_INLINE u32 bonk_max32(u32 a, u32 b) { return f32(a) > f32(b) ? a : b; }
BONK_INLINE u64 bonk_min64(u64 a, u64 b) { return f64(a) < f64(b) ? a : b; }
BONK_INLINE u64 bonk_max64(u64 a, u64 b) { return f64(a) > f64(b) ? a : b; }
BONK_INLINE u32x4 bonk_minps(u32x4 a, u32x4 b)
{
    i32x4 m = BONK_BC(f32x4, a) < BONK_BC(f32x4, b);
    return (a & (u32x4)m) | (b & ~(u32x4)m);
}
BONK_INLINE u32x4 bonk_maxps(u32x4 a, u32x4 b)
{
    i32x4 m = BONK_BC(f32x4, a) > BONK_BC(f32x4, b);
    return (a & (u32x4)m) | (b & ~(u32x4)m);
}
BONK_INLINE u32x4 bonk_minpd(u32x4 a, u32x4 b)
{
    i64x2 m = BONK_BC(f64x2, a) < BONK_BC(f64x2, b);
    return BONK_BC(u32x4, (BONK_BC(u64x2, a) & (u64x2)m) | (BONK_BC(u64x2, b) & ~(u64x2)m));
}
BONK_INLINE u32x4 bonk_maxpd(u32x4 a, u32x4 b)
{
    i64x2 m = BONK_BC(f64x2, a) > BONK_BC(f64x2, b);
    return BONK_BC(u32x4, (BONK_BC(u64x2, a) & (u64x2)m) | (BONK_BC(u64x2, b) & ~(u64x2)m));
}

// cmpss/cmpps predicates 0..7: eq lt le unord neq nlt nle ord.
BONK_INLINE bool bonk_fcmp(double a, double b, int p)
{
    switch (p & 7)
    {
        case 0: return a == b;
        case 1: return a < b;
        case 2: return a <= b;
        case 3: return __builtin_isunordered(a, b);
        case 4: return !(a == b);
        case 5: return !(a < b);
        case 6: return !(a <= b);
        default: return !__builtin_isunordered(a, b);
    }
}
#define BONK_FCMP_VEC(a, b, p) \
    ((p & 7) == 0 ? ((a) == (b)) : (p & 7) == 1 ? ((a) < (b)) : (p & 7) == 2 ? ((a) <= (b)) : \
     (p & 7) == 3 ? (((a) != (a)) | ((b) != (b))) : (p & 7) == 4 ? ((a) != (b)) : \
     (p & 7) == 5 ? ~((a) < (b)) : (p & 7) == 6 ? ~((a) <= (b)) : (((a) == (a)) & ((b) == (b))))
BONK_INLINE u32x4 bonk_cmpps(u32x4 a, u32x4 b, int p)
{
    f32x4 x = BONK_BC(f32x4, a), y = BONK_BC(f32x4, b);
    return (u32x4)(BONK_FCMP_VEC(x, y, p));
}
BONK_INLINE u32x4 bonk_cmppd(u32x4 a, u32x4 b, int p)
{
    f64x2 x = BONK_BC(f64x2, a), y = BONK_BC(f64x2, b);
    return BONK_BC(u32x4, (u64x2)(BONK_FCMP_VEC(x, y, p)));
}

// Truncating conversions: out of range or NaN gives the "integer indefinite" value (only the sign bit set).
BONK_INLINE u32 bonk_cvtt_f32_i32(float f) { return (f >= -2147483648.0f && f < 2147483648.0f) ? (u32)(i32)f : 0x80000000u; }
BONK_INLINE u32 bonk_cvtt_f64_i32(double d) { return (d > -2147483649.0 && d < 2147483648.0) ? (u32)(i32)d : 0x80000000u; }
BONK_INLINE u64 bonk_cvtt_f32_i64(float f) { return (f >= -9223372036854775808.0f && f < 9223372036854775808.0f) ? (u64)(i64)f : 0x8000000000000000ull; }
BONK_INLINE u64 bonk_cvtt_f64_i64(double d) { return (d >= -9223372036854775808.0 && d < 9223372036854775808.0) ? (u64)(i64)d : 0x8000000000000000ull; }
BONK_INLINE u32x4 bonk_cvttps2dq(u32x4 v)
{
    u32x4 r;
    for (int i = 0; i < 4; i++) r[i] = bonk_cvtt_f32_i32(f32(v[i]));
    return r;
}
BONK_INLINE u32x4 bonk_cvttpd2dq(u32x4 v)
{
    u32x4 r = {bonk_cvtt_f64_i32(f64(lo64(v))), bonk_cvtt_f64_i32(f64(hi64(v))), 0, 0};
    return r;
}

// Packed integer shifts: a count above the element width gives 0 (or all sign bits for psra).
BONK_INLINE u32x4 bonk_psllq(u32x4 v, u64 c) { return c > 63 ? (u32x4){0, 0, 0, 0} : BONK_BC(u32x4, BONK_BC(u64x2, v) << c); }
BONK_INLINE u32x4 bonk_psrlq(u32x4 v, u64 c) { return c > 63 ? (u32x4){0, 0, 0, 0} : BONK_BC(u32x4, BONK_BC(u64x2, v) >> c); }
BONK_INLINE u32x4 bonk_pslld(u32x4 v, u64 c) { return c > 31 ? (u32x4){0, 0, 0, 0} : v << (u32)c; }
BONK_INLINE u32x4 bonk_psrld(u32x4 v, u64 c) { return c > 31 ? (u32x4){0, 0, 0, 0} : v >> (u32)c; }
BONK_INLINE u32x4 bonk_psrad(u32x4 v, u64 c) { return BONK_BC(u32x4, BONK_BC(i32x4, v) >> (i32)(c > 31 ? 31 : c)); }

BONK_INLINE u32x4 bonk_pmuludq(u32x4 a, u32x4 b)
{
    u64x2 r = {(u64)a[0] * b[0], (u64)a[2] * b[2]};
    return BONK_BC(u32x4, r);
}
BONK_INLINE u32x4 bonk_packuswb(u32x4 a, u32x4 b)
{
    i16x8 x = BONK_BC(i16x8, a), y = BONK_BC(i16x8, b);
    u8x16 r;
    for (int i = 0; i < 8; i++)
    {
        r[i] = x[i] < 0 ? 0 : x[i] > 255 ? 255 : (u8)x[i];
        r[i + 8] = y[i] < 0 ? 0 : y[i] > 255 ? 255 : (u8)y[i];
    }
    return BONK_BC(u32x4, r);
}
BONK_INLINE u32 bonk_movmskps(u32x4 v) { return (v[0] >> 31) | ((v[1] >> 31) << 1) | ((v[2] >> 31) << 2) | ((v[3] >> 31) << 3); }
BONK_INLINE u32 bonk_movmskpd(u32x4 v) { return (u32)((lo64(v) >> 63) | ((hi64(v) >> 63) << 1)); }

// Two-source shuffle on 32-bit lanes with compile-time indices (0..3 = a, 4..7 = b).
#define BONK_SHUF32(a, b, i0, i1, i2, i3) __builtin_shufflevector((u32x4)(a), (u32x4)(b), i0, i1, i2, i3)
#define BONK_SHUF64(a, b, i0, i1) BONK_BC(u32x4, __builtin_shufflevector(BONK_BC(u64x2, a), BONK_BC(u64x2, b), i0, i1))
#define BONK_SHUF16(a, b, ...) BONK_BC(u32x4, __builtin_shufflevector(BONK_BC(u16x8, a), BONK_BC(u16x8, b), __VA_ARGS__))
#define BONK_SHUF8(a, b, ...) BONK_BC(u32x4, __builtin_shufflevector(BONK_BC(u8x16, a), BONK_BC(u8x16, b), __VA_ARGS__))

// ---------------------------------------------------------------------------------------------------------------
// Environment hooks. The including build defines how guest image addresses map to host addresses, and supplies
// the dispatcher for indirect calls/jumps.
//   BONK_IMG(va)       host address of original virtual address va (code or data)
//   bonk_call(cpu, t)  call guest code address t (indirect call)
//   bonk_jump(cpu)     tail-jump to guest code address cpu->target (indirect jump that leaves the function)
//   bonk_eh_landing()  called inside a catch handler: keeps the in-flight exception and returns the token the guest
//                      landing pad receives in rax (it later passes it to __cxa_begin_catch/_Unwind_Resume)
// ---------------------------------------------------------------------------------------------------------------
#ifndef BONK_IMG
extern "C" u64 bonk_image_base;
#define BONK_IMG(va) (bonk_image_base + (u64)(va))
#endif
extern "C" void bonk_call(BonkCpu* cpu, u64 target);
extern "C" void bonk_jump(BonkCpu* cpu);
extern "C" u64 bonk_eh_landing();
extern "C" [[noreturn]] void bonk_bad_jump(BonkCpu* cpu, u64 from, u64 target);
