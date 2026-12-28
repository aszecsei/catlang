#include <stddef.h>
#include <stdint.h>

#pragma pack(push, 1)
typedef struct { uint8_t a; uint32_t b; } Small;
#pragma pack(pop)
#pragma pack(push, 2)
typedef struct { uint8_t a; uint32_t b; uint8_t c; } Half;
#pragma pack(pop)
/* A struct of its own, with the ordinary layout, in a packed one. */
typedef struct { uint8_t r; uint16_t g; } Plain;
#pragma pack(push, 1)
typedef struct { uint8_t a; Plain plain; uint64_t b; } Outer;
#pragma pack(pop)

int sizes(int i) {
    int all[] = {sizeof(Small), sizeof(Outer), sizeof(Half), offsetof(Half, b), offsetof(Outer, b), _Alignof(Half)};
    return all[i];
}
Outer change(Outer o) { o.a++; o.plain.g *= 2; o.b += 1; return o; }
uint32_t read_small(const Small *s) { return s->a + s->b; }
void fill(Half *h) { h->a = 1; h->b = 70000; h->c = 3; }
