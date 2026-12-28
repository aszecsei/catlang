/* What CatLang needs from a platform without an operating system. compiler/README.md describes it. */
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

/* --- Text --- */

/* The emulator mGBA shows text that is written to these addresses. Nothing happens on a real console. */
#define LOG_TEXT ((volatile char *)0x04FFF600)
#define LOG_SEND (*(volatile uint16_t *)0x04FFF700)
#define LOG_ENABLE (*(volatile uint16_t *)0x04FFF780)
#define LOG_SIZE 256

static size_t log_length;

static void send_line(bool is_error) {
    if (log_length < LOG_SIZE) LOG_TEXT[log_length] = 0;
    LOG_SEND = 0x100 | (is_error ? 1 : 3);
    log_length = 0;
}

void cat_platform_write(const uint8_t *text, size_t size, bool is_error) {
    LOG_ENABLE = 0xC0DE;
    if (LOG_ENABLE != 0x1DEA) return;
    for (size_t i = 0; i < size; i++) {
        if (text[i] == '\n' || log_length == LOG_SIZE) send_line(is_error);
        if (text[i] != '\n') LOG_TEXT[log_length++] = (char)text[i];
    }
}

/* A red screen shows that the game has stopped after a mistake. */
_Noreturn void cat_platform_stop(void) {
    *(volatile uint16_t *)0x04000000 = 0;
    *(volatile uint16_t *)0x05000000 = 0x001F;
    for (;;) {}
}

/* --- Memory --- */

/* The free pieces of memory, ordered by their addresses. Two of them are never next to each other. */
typedef struct piece {
    size_t size;
    struct piece *next;
} piece;

extern uint8_t __heap_start[], __heap_end[];
static piece *first_piece;
static bool has_heap;

/* Every size is a multiple of the size of a piece, so that what is left can always become one. */
static size_t rounded(size_t size) { return (size + sizeof(piece) - 1) & ~(sizeof(piece) - 1); }

void cat_platform_free(void *memory, size_t size) {
    piece *freed = memory, *before = NULL, *after = first_piece;
    freed->size = rounded(size);
    while (after && after < freed) {
        before = after;
        after = after->next;
    }
    freed->next = after;
    if (after && (uint8_t *)freed + freed->size == (uint8_t *)after) {
        freed->size += after->size;
        freed->next = after->next;
    }
    if (!before) {
        first_piece = freed;
    } else if ((uint8_t *)before + before->size == (uint8_t *)freed) {
        before->size += freed->size;
        before->next = freed->next;
    } else {
        before->next = freed;
    }
}

void *cat_platform_allocate(size_t size, size_t align) {
    if (!has_heap) {
        has_heap = true;
        cat_platform_free(__heap_start, (size_t)(__heap_end - __heap_start));
    }
    if (size == 0 || size > (size_t)(__heap_end - __heap_start)) return NULL;
    size = rounded(size);
    if (align < sizeof(piece)) align = sizeof(piece);
    for (piece **link = &first_piece; *link; link = &(*link)->next) {
        piece *found = *link;
        size_t before = -(uintptr_t)found & (align - 1);
        if (found->size < before || found->size - before < size) continue;
        size_t after = found->size - before - size;
        piece *next = found->next;
        uint8_t *memory = (uint8_t *)found + before;
        if (after) {
            piece *rest = (piece *)(memory + size);
            rest->size = after;
            rest->next = next;
            next = rest;
        }
        if (before) {
            found->size = before;
            found->next = next;
        } else {
            *link = next;
        }
        return memory;
    }
    return NULL;
}

/* --- Functions that Clang calls --- */

void *memcpy(void *restrict to, const void *restrict from, size_t size) {
    uint8_t *t = to;
    const uint8_t *f = from;
    if ((((uintptr_t)t | (uintptr_t)f) & 3) == 0) {
        for (; size >= 4; size -= 4, t += 4, f += 4) *(uint32_t *)t = *(const uint32_t *)f;
    }
    while (size--) *t++ = *f++;
    return to;
}

void *memmove(void *to, const void *from, size_t size) {
    uint8_t *t = to;
    const uint8_t *f = from;
    if (t <= f || t >= f + size) return memcpy(to, from, size);
    while (size--) t[size] = f[size];
    return to;
}

void *memset(void *to, int value, size_t size) {
    uint8_t *t = to;
    uint32_t word = (uint8_t)value * 0x01010101u;
    if (((uintptr_t)t & 3) == 0) {
        for (; size >= 4; size -= 4, t += 4) *(uint32_t *)t = word;
    }
    while (size--) *t++ = (uint8_t)value;
    return to;
}

int memcmp(const void *a, const void *b, size_t size) {
    const uint8_t *x = a, *y = b;
    for (; size--; x++, y++) if (*x != *y) return *x - *y;
    return 0;
}

/* The names that Clang uses for ARM. `memset` has its parameters in another order there. */
void __aeabi_memcpy(void *to, const void *from, size_t size) { memcpy(to, from, size); }
void __aeabi_memcpy4(void *to, const void *from, size_t size) { memcpy(to, from, size); }
void __aeabi_memcpy8(void *to, const void *from, size_t size) { memcpy(to, from, size); }
void __aeabi_memmove(void *to, const void *from, size_t size) { memmove(to, from, size); }
void __aeabi_memmove4(void *to, const void *from, size_t size) { memmove(to, from, size); }
void __aeabi_memmove8(void *to, const void *from, size_t size) { memmove(to, from, size); }
void __aeabi_memset(void *to, size_t size, int value) { memset(to, value, size); }
void __aeabi_memset4(void *to, size_t size, int value) { memset(to, value, size); }
void __aeabi_memset8(void *to, size_t size, int value) { memset(to, value, size); }
void __aeabi_memclr(void *to, size_t size) { memset(to, 0, size); }
void __aeabi_memclr4(void *to, size_t size) { memset(to, 0, size); }
void __aeabi_memclr8(void *to, size_t size) { memset(to, 0, size); }
