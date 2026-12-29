/* The processor cannot divide or count bits, and calculates with 32 bits at once. Clang calls these functions for the rest, and
   numbers.s contains the ones that give two results. The ones for `f32` and `f64` are not here. They are a part of
   compiler-rt: https://compiler-rt.llvm.org */
#include <stdint.h>

/* The parts of a number with 64 bits. */
typedef union {
    uint64_t whole;
    struct { uint32_t low, high; } part;
} wide;

uint32_t gba_divide(uint32_t a, uint32_t b, uint32_t *rest) {
    uint32_t result = 0, left = 0;
    for (int i = 0; i < 32; i++) {
        uint32_t carry = left >> 31;
        left = left << 1 | a >> 31;
        a <<= 1;
        result <<= 1;
        if (carry || left >= b) {
            left -= b;
            result |= 1;
        }
    }
    *rest = left;
    return result;
}

uint64_t gba_divide_wide(uint64_t a, uint64_t b, uint64_t *rest) {
    uint64_t result = 0, left = 0;
    for (int i = 0; i < 64; i++) {
        uint32_t carry = (uint32_t)(left >> 63);
        left = left << 1 | a >> 63;
        a <<= 1;
        result <<= 1;
        if (carry || left >= b) {
            left -= b;
            result |= 1;
        }
    }
    *rest = left;
    return result;
}

int32_t gba_divide_signed(int32_t a, int32_t b, int32_t *rest) {
    uint32_t left;
    uint32_t result = gba_divide(a < 0 ? -(uint32_t)a : (uint32_t)a, b < 0 ? -(uint32_t)b : (uint32_t)b, &left);
    *rest = (int32_t)(a < 0 ? -left : left);
    return (int32_t)((a < 0) != (b < 0) ? -result : result);
}

int64_t gba_divide_wide_signed(int64_t a, int64_t b, int64_t *rest) {
    uint64_t left;
    uint64_t result = gba_divide_wide(a < 0 ? -(uint64_t)a : (uint64_t)a, b < 0 ? -(uint64_t)b : (uint64_t)b, &left);
    *rest = (int64_t)(a < 0 ? -left : left);
    return (int64_t)((a < 0) != (b < 0) ? -result : result);
}

uint32_t __aeabi_uidiv(uint32_t a, uint32_t b) { uint32_t rest; return gba_divide(a, b, &rest); }
int32_t __aeabi_idiv(int32_t a, int32_t b) { int32_t rest; return gba_divide_signed(a, b, &rest); }

/* The number of 0 bits above the highest 1. */
int __clzsi2(uint32_t a) {
    int count = 32;
    for (int half = 16; half > 0; half /= 2) {
        if (a >> half) a >>= half, count -= half;
    }
    return count - (int)a;
}

uint64_t __aeabi_lmul(uint64_t a, uint64_t b) {
    wide x = {a}, y = {b}, result;
    uint32_t a0 = x.part.low & 0xFFFF, a1 = x.part.low >> 16, b0 = y.part.low & 0xFFFF, b1 = y.part.low >> 16;
    uint32_t low = a0 * b0, middle = a1 * b0 + (low >> 16), other = a0 * b1 + (middle & 0xFFFF);
    result.part.low = other << 16 | (low & 0xFFFF);
    result.part.high = a1 * b1 + (middle >> 16) + (other >> 16) + x.part.low * y.part.high + x.part.high * y.part.low;
    return result.whole;
}

uint64_t __aeabi_llsl(uint64_t a, int32_t n) {
    wide x = {a};
    if (n == 0) return a;
    if (n >= 32) x.part.high = x.part.low << (n - 32), x.part.low = 0;
    else x.part.high = x.part.high << n | x.part.low >> (32 - n), x.part.low <<= n;
    return x.whole;
}

uint64_t __aeabi_llsr(uint64_t a, int32_t n) {
    wide x = {a};
    if (n == 0) return a;
    if (n >= 32) x.part.low = x.part.high >> (n - 32), x.part.high = 0;
    else x.part.low = x.part.low >> n | x.part.high << (32 - n), x.part.high >>= n;
    return x.whole;
}

int64_t __aeabi_lasr(int64_t a, int32_t n) {
    wide x = {(uint64_t)a};
    int32_t high = (int32_t)x.part.high;
    if (n == 0) return a;
    if (n >= 32) x.part.low = (uint32_t)(high >> (n - 32)), x.part.high = (uint32_t)(high >> 31);
    else x.part.low = x.part.low >> n | x.part.high << (32 - n), x.part.high = (uint32_t)(high >> n);
    return (int64_t)x.whole;
}

int __aeabi_ulcmp(uint64_t a, uint64_t b) { return a < b ? -1 : a > b; }
int __aeabi_lcmp(int64_t a, int64_t b) { return a < b ? -1 : a > b; }
