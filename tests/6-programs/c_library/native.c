#include <stdarg.h>
#include <stdbool.h>
#include <stdint.h>
#include <string.h>

typedef struct { float x, y; } Vec2;
typedef struct { uint8_t r, g, b, a; } Color;
typedef struct { int8_t tag; double value; Color colors[3]; const char *name; } Mixed;
typedef union { int32_t i; float f; uint8_t bytes[8]; } Value;
typedef struct { _Alignas(16) float m[4]; } Row;
typedef int (*Handler)(int code, void *data);

Vec2 add(Vec2 a, Vec2 b) { return (Vec2){a.x + b.x, a.y + b.y}; }
uint32_t pack(Color c) { return (uint32_t)c.r << 24 | c.g << 16 | c.b << 8 | c.a; }
Mixed change(Mixed m) { m.tag = -m.tag; m.value *= 2; m.colors[2].b = 7; return m; }
Value as_value(float f) { return (Value){.f = f}; }
int32_t value_bits(Value v) { return v.i; }
bool is_aligned(const Row *row) { return (uintptr_t)row % 16 == 0 && sizeof(Row) == 16; }
int sum(int count, ...) {
    va_list args;
    va_start(args, count);
    double total = 0;
    for (int i = 0; i < count; i++) total += i % 2 ? va_arg(args, double) : va_arg(args, int);
    va_end(args);
    return (int)total;
}

static Handler handler;
static void *data;
void set_handler(Handler h, void *d) { handler = h; data = d; }
int fire(int code) { return handler ? handler(code, data) : -1; }
Handler get_handler(void) { return handler; }
void *find_function(const char *name) { return strcmp(name, "fire") == 0 ? (void *)(uintptr_t)fire : 0; }
int call_address(void *function, int code) { return ((Handler)(uintptr_t)function)(code, 0); }
int length_of(const char *text) { return text ? (int)strlen(text) : -1; }
int length_of_utf16(const uint16_t *text) {
    int length = 0;
    while (text && text[length]) length++;
    return text ? length : -1;
}
const char *find_name(int id) { return id == 1 ? "Tom" : 0; }

extern int32_t cat_double(int32_t);
int call_back_into_catlang(int n) { return cat_double(n) + 1; }
