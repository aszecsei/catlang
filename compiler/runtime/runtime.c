/* The part of every CatLang program that is written in C. The compiler puts it in front of the code that it generates. */

#include <math.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#endif

typedef struct {
    const uint8_t *ptr;
    size_t len;
} cat_string;

/* A failure that `main` returns ends the program with 1, so a program that was stopped uses another number. */
enum { CAT_STOPPED = 2 };

static void cat_start(void) {
#ifdef _WIN32
    /* Without this, Windows writes \r\n for every \n. */
    _setmode(_fileno(stdout), _O_BINARY);
    _setmode(_fileno(stderr), _O_BINARY);
#endif
}

_Noreturn static void cat_panic(int line, cat_string message) {
    fflush(stdout);
    fprintf(stderr, "%s:%d: stopped: ", CAT_FILE, line);
    fwrite(message.ptr, 1, message.len, stderr);
    fputc('\n', stderr);
    exit(CAT_STOPPED);
}

_Noreturn static void cat_fail(int line, const char *message) {
    cat_panic(line, (cat_string){(const uint8_t *)message, strlen(message)});
}

_Noreturn static void cat_fail_index(int line, size_t index, size_t length) {
    char text[100];
    snprintf(text, sizeof text, "index %llu is out of bounds for the length %llu", (unsigned long long)index,
             (unsigned long long)length);
    cat_fail(line, text);
}

_Noreturn static void cat_fail_range(int line, size_t start, size_t stop, size_t length) {
    char text[140];
    snprintf(text, sizeof text, "the range from %llu to %llu is out of bounds for the length %llu",
             (unsigned long long)start, (unsigned long long)stop, (unsigned long long)length);
    cat_fail(line, text);
}

/* The address of every value of type (), which has no memory of its own. */
static char cat_nothing;

static bool cat_string_equal(cat_string a, cat_string b) {
    return a.len == b.len && (a.len == 0 || memcmp(a.ptr, b.ptr, a.len) == 0);
}

/* A `dyn` value: the address of a value, and the functions for its type. */
typedef void (*cat_function)(void);
typedef struct {
    char *value;
    const cat_function *table;
} cat_dyn;

/* The functions of core.cat that have no body there. */

static void cat_core_write(cat_string s, bool is_error) { fwrite(s.ptr, 1, s.len, is_error ? stderr : stdout); }
static uint32_t cat_core_char(uint32_t code) { return code; }

static cat_string cat_core_text_unsigned(uint64_t n, int32_t base, uint8_t *buffer) {
    size_t start = 64;
    do buffer[--start] = "0123456789abcdef"[n % base];
    while (n /= base);
    return (cat_string){buffer + start, 64 - start};
}

static cat_string cat_core_text_signed(int64_t n, int32_t base, uint8_t *buffer) {
    if (n >= 0) return cat_core_text_unsigned(n, base, buffer);
    cat_string digits = cat_core_text_unsigned(0 - (uint64_t)n, base, buffer + 1);
    uint8_t *start = (uint8_t *)digits.ptr - 1;
    *start = '-';
    return (cat_string){start, digits.len + 1};
}

static cat_string cat_core_text_char(uint32_t c, uint8_t *buffer) {
    size_t n = 0;
    if (c < 0x80) {
        buffer[n++] = c;
    } else if (c < 0x800) {
        buffer[n++] = 0xC0 | c >> 6;
        buffer[n++] = 0x80 | (c & 0x3F);
    } else if (c < 0x10000) {
        buffer[n++] = 0xE0 | c >> 12;
        buffer[n++] = 0x80 | (c >> 6 & 0x3F);
        buffer[n++] = 0x80 | (c & 0x3F);
    } else {
        buffer[n++] = 0xF0 | c >> 18;
        buffer[n++] = 0x80 | (c >> 12 & 0x3F);
        buffer[n++] = 0x80 | (c >> 6 & 0x3F);
        buffer[n++] = 0x80 | (c & 0x3F);
    }
    return (cat_string){buffer, n};
}

/* Lays out digits such as "-1.25e+03", which are the fewest that identify the number. */
static cat_string cat_text_digits(const char *text, uint8_t *buffer) {
    char digits[32];
    int count = 0;
    size_t n = 0;
    const char *p = text;

    if (*p == '-') buffer[n++] = *p++;
    for (; *p != 'e'; p++)
        if (*p != '.') digits[count++] = *p;
    int exponent = atoi(p + 1);

    if (exponent < -5 || exponent > 15) {
        buffer[n++] = digits[0];
        buffer[n++] = '.';
        for (int i = 1; i < count; i++) buffer[n++] = digits[i];
        if (count == 1) buffer[n++] = '0';
        n += sprintf((char *)buffer + n, "e%d", exponent);
    } else if (exponent < 0) {
        buffer[n++] = '0';
        buffer[n++] = '.';
        for (int i = -1; i > exponent; i--) buffer[n++] = '0';
        for (int i = 0; i < count; i++) buffer[n++] = digits[i];
    } else {
        for (int i = 0; i <= exponent; i++) buffer[n++] = i < count ? digits[i] : '0';
        buffer[n++] = '.';
        for (int i = exponent + 1; i < count; i++) buffer[n++] = digits[i];
        if (count <= exponent + 1) buffer[n++] = '0';
    }
    return (cat_string){buffer, n};
}

static bool cat_text_special(double n, cat_string *result) {
    const char *text = isnan(n) ? "nan" : n < 0 ? "-inf" : "inf";
    *result = (cat_string){(const uint8_t *)text, strlen(text)};
    return isnan(n) || isinf(n);
}

static cat_string cat_core_text_f64(double n, uint8_t *buffer) {
    char text[40];
    cat_string special;
    if (cat_text_special(n, &special)) return special;
    for (int precision = 0; precision < 17; precision++) {
        snprintf(text, sizeof text, "%.*e", precision, n);
        if (strtod(text, NULL) == n) break;
    }
    return cat_text_digits(text, buffer);
}

static cat_string cat_core_text_f32(float n, uint8_t *buffer) {
    char text[40];
    cat_string special;
    if (cat_text_special(n, &special)) return special;
    for (int precision = 0; precision < 9; precision++) {
        snprintf(text, sizeof text, "%.*e", precision, n);
        if (strtof(text, NULL) == n) break;
    }
    return cat_text_digits(text, buffer);
}

static cat_string cat_core_text_decimals(double n, int32_t decimals, uint8_t *buffer) {
    cat_string special;
    if (cat_text_special(n, &special)) return special;
    return (cat_string){buffer, sprintf((char *)buffer, "%.*f", decimals, n)};
}
