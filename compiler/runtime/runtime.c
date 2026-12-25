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

static void cat_write_string(FILE *out, cat_string s) { fwrite(s.ptr, 1, s.len, out); }
static void cat_write_char(FILE *out, uint32_t c) {
    if (c < 0x80) {
        fputc(c, out);
    } else if (c < 0x800) {
        fputc(0xC0 | c >> 6, out);
        fputc(0x80 | (c & 0x3F), out);
    } else if (c < 0x10000) {
        fputc(0xE0 | c >> 12, out);
        fputc(0x80 | (c >> 6 & 0x3F), out);
        fputc(0x80 | (c & 0x3F), out);
    } else {
        fputc(0xF0 | c >> 18, out);
        fputc(0x80 | (c >> 12 & 0x3F), out);
        fputc(0x80 | (c >> 6 & 0x3F), out);
        fputc(0x80 | (c & 0x3F), out);
    }
}

static void cat_write_bool(FILE *out, bool b) { fputs(b ? "true" : "false", out); }
static void cat_write_int(FILE *out, int64_t n) { fprintf(out, "%lld", (long long)n); }
static void cat_write_uint(FILE *out, uint64_t n) { fprintf(out, "%llu", (unsigned long long)n); }

/* Writes digits such as "-1.25e+03", in which the digits are the fewest that identify the number. */
static void cat_write_digits(FILE *out, const char *text) {
    char digits[32];
    int count = 0;
    const char *p = text;

    if (*p == '-') fputc(*p++, out);
    for (; *p != 'e'; p++)
        if (*p != '.') digits[count++] = *p;
    int exponent = atoi(p + 1);

    if (exponent < -5 || exponent > 15) {
        fputc(digits[0], out);
        fputc('.', out);
        if (count > 1) fwrite(digits + 1, 1, count - 1, out);
        else fputc('0', out);
        fprintf(out, "e%d", exponent);
        return;
    }

    if (exponent < 0) {
        fputs("0.", out);
        for (int i = -1; i > exponent; i--) fputc('0', out);
        fwrite(digits, 1, count, out);
        return;
    }

    for (int i = 0; i <= exponent; i++) fputc(i < count ? digits[i] : '0', out);
    fputc('.', out);
    if (count > exponent + 1) fwrite(digits + exponent + 1, 1, count - exponent - 1, out);
    else fputc('0', out);
}

static bool cat_write_special(FILE *out, double n) {
    if (isnan(n)) fputs("nan", out);
    else if (isinf(n)) fputs(n < 0 ? "-inf" : "inf", out);
    else return false;
    return true;
}

static void cat_write_f64(FILE *out, double n) {
    char text[40];
    if (cat_write_special(out, n)) return;
    for (int precision = 0; precision < 17; precision++) {
        snprintf(text, sizeof text, "%.*e", precision, n);
        if (strtod(text, NULL) == n) break;
    }
    cat_write_digits(out, text);
}

static void cat_write_f32(FILE *out, float n) {
    char text[40];
    if (cat_write_special(out, n)) return;
    for (int precision = 0; precision < 9; precision++) {
        snprintf(text, sizeof text, "%.*e", precision, n);
        if (strtof(text, NULL) == n) break;
    }
    cat_write_digits(out, text);
}
