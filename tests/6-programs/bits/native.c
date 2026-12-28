#include <stddef.h>
#include <stdint.h>

typedef uint16_t Control;
typedef struct { uint8_t kind; Control control; uint8_t last; } Packet;

int sizes(int i) {
    int all[] = {sizeof(Packet), offsetof(Packet, control), offsetof(Packet, last)};
    return all[i];
}
Control show_page(Control c) { return c | 1 << 4; }
Packet next_mode(Packet p) { p.control++; p.last = p.control & 7; return p; }
void clear(Control *c) { *c = 0x8000; }
uint32_t apply(uint32_t (*change)(uint32_t), uint32_t flags) { return change(flags); }
