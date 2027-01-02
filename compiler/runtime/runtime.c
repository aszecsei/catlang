/* The part of every CatLang program that is written in C. The compiler puts it in front of the code that it generates. */

/* Without this, some systems hide the functions that are not part of the C standard. */
#define _DEFAULT_SOURCE
#define _DARWIN_C_SOURCE

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef CAT_NO_SYSTEM

/* What a platform without an operating system has to provide. Clang also calls `memcpy`, `memmove`, `memset`, and `memcmp`. */

/* Shows text to the programmer, for example in an emulator. `is_error` is for messages about a mistake. */
void cat_platform_write(const uint8_t *text, size_t size, bool is_error);
/* Called after a failed check, whose message was written before. */
_Noreturn void cat_platform_stop(void);
/* Gives memory for `size` bytes, at a multiple of `align`, or NULL if there is not enough. */
void *cat_platform_allocate(size_t size, size_t align);
/* `size` is the one that the memory was allocated with. */
void cat_platform_free(void *memory, size_t size);

void *memcpy(void *restrict to, const void *restrict from, size_t size);
void *memset(void *to, int byte, size_t size);
int memcmp(const void *a, const void *b, size_t size);
/* There is only one thread. */
#define CAT_EACH_THREAD

#else

#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#define CAT_EACH_THREAD _Thread_local

#endif

#ifdef CAT_NO_SYSTEM
#elif defined _WIN32
#include <fcntl.h>
#include <io.h>
#include <malloc.h>
#elif defined CAT_DEBUG
#include <signal.h>
#include <sys/mman.h>
#endif

/* The name that the linker uses for a C function. macOS and 32-bit Windows put `_` before it. */
#define CAT_TEXT_OF(prefix) #prefix
#define CAT_PREFIX(prefix) CAT_TEXT_OF(prefix)
#define CAT_SYMBOL(name) CAT_PREFIX(__USER_LABEL_PREFIX__) name

/* A program can be one file or several. In several, only the first one has the variables below, and every other part is there once. */
#if defined CAT_UNIT
#define CAT_STATE extern
#define CAT_DECLARE extern
#define CAT_DEFINE
#elif defined CAT_MAIN_UNIT
#define CAT_STATE
#define CAT_DECLARE extern
#define CAT_DEFINE
#else
#define CAT_STATE static
#define CAT_DECLARE static
#define CAT_DEFINE static
#endif

typedef struct {
    const uint8_t *ptr;
    size_t len;
} cat_string;

/* A failure that `main` returns ends the program with 1, so a program that was stopped uses another number. */
enum { CAT_STOPPED = 2 };

#ifdef CAT_DEBUG
/* The line that is running, for a message about code that has no line of its own. The compiler keeps it up to date. */
CAT_STATE CAT_EACH_THREAD const char *cat_where;
/* At the start of a function, this makes the line of its caller the running one again when the function returns. */
#define CAT_KEEP_WHERE __attribute__((cleanup(cat_return_to))) const char *cat_caller = cat_where
__attribute__((always_inline)) static inline void cat_return_to(const char **caller) { cat_where = *caller; }
static void cat_start_heap(void);
#endif

/* Restores the terminal, if the program has changed it. A message can be read only afterwards. */
CAT_STATE void (*cat_before_stop)(void);
static void cat_restore_before_stop(void) {
    if (cat_before_stop) cat_before_stop();
}

#ifdef CAT_NO_CONSOLE

/* A program for Windows without a console. Output that leads nowhere goes to the debugger, and the last message also
   appears in a window. */

__declspec(dllimport) int __stdcall MessageBoxW(void *, const wchar_t *, const wchar_t *, unsigned);
__declspec(dllimport) void __stdcall OutputDebugStringW(const wchar_t *);
__declspec(dllimport) void __stdcall AcquireSRWLockExclusive(void **);
__declspec(dllimport) void __stdcall ReleaseSRWLockExclusive(void **);
__declspec(dllimport) unsigned long __stdcall GetModuleFileNameW(void *, wchar_t *, unsigned long);
__declspec(dllimport) int __stdcall MultiByteToWideChar(unsigned, unsigned long, const char *, int, wchar_t *, int);
__declspec(dllimport) void *__stdcall CreateThread(void *, size_t, unsigned long(__stdcall *)(void *), void *, unsigned long, unsigned long *);
__declspec(dllimport) unsigned long __stdcall WaitForSingleObject(void *, unsigned long);
__declspec(dllimport) void __stdcall Sleep(unsigned long);

/* What does not fit is left out. */
enum { CAT_MOST_MESSAGE = 2000 };
CAT_STATE CAT_EACH_THREAD char cat_message[CAT_MOST_MESSAGE];
CAT_STATE CAT_EACH_THREAD size_t cat_message_length;
CAT_STATE CAT_EACH_THREAD bool cat_is_message;

static unsigned long __stdcall cat_show_message(void *text) {
    wchar_t path[1024];
    path[GetModuleFileNameW(NULL, path, 1023)] = 0;
    const wchar_t *name = wcsrchr(path, L'\\');
    MessageBoxW(NULL, text, name ? name + 1 : path, 0x10 | 0x10000 | 0x40000 /* MB_ICONERROR, MB_SETFOREGROUND, MB_TOPMOST */);
    return 0;
}

/* A debugger shows each text on its own, so the parts of a line are collected here. */
typedef struct {
    char text[1024];
    size_t length;
} cat_log;
CAT_STATE cat_log cat_output_log, cat_error_log;
CAT_STATE void *cat_log_lock;

/* Sends the start of the text, and keeps the rest. */
static void cat_send_log(cat_log *log, size_t length) {
    wchar_t wide[sizeof log->text + 1];
    if (!length) return;
    wide[MultiByteToWideChar(65001 /* CP_UTF8 */, 0, log->text, (int)length, wide, sizeof log->text)] = 0;
    OutputDebugStringW(wide);
    log->length -= length;
    memmove(log->text, log->text + length, log->length);
}

static void cat_write_log(cat_log *log, cat_string s) {
    AcquireSRWLockExclusive(&cat_log_lock);
    for (size_t i = 0; i < s.len; i++) {
        log->text[log->length++] = (char)s.ptr[i];
        if (s.ptr[i] == '\n') {
            cat_send_log(log, log->length);
        } else if (log->length == sizeof log->text) {
            /* The last character can be incomplete, so it stays. */
            size_t end = log->length - 1;
            while (end > 0 && ((uint8_t)log->text[end] & 0xC0) == 0x80) end--;
            cat_send_log(log, end ? end : log->length);
        }
    }
    ReleaseSRWLockExclusive(&cat_log_lock);
}

/* Sends lines that have no end yet. */
static void cat_finish_log(void) {
    AcquireSRWLockExclusive(&cat_log_lock);
    cat_send_log(&cat_output_log, cat_output_log.length);
    cat_send_log(&cat_error_log, cat_error_log.length);
    ReleaseSRWLockExclusive(&cat_log_lock);
}

#endif

CAT_STATE int cat_argument_count;
CAT_STATE char **cat_arguments;

static void cat_start(int argument_count, char **arguments) {
    cat_argument_count = argument_count;
    cat_arguments = arguments;
#if defined _WIN32 && !defined CAT_NO_SYSTEM
    /* Without this, Windows writes \r\n for every \n. */
    _setmode(_fileno(stdout), _O_BINARY);
    _setmode(_fileno(stderr), _O_BINARY);
#endif
#ifdef CAT_NO_CONSOLE
    atexit(cat_finish_log);
#endif
#ifdef CAT_DEBUG
    cat_start_heap();
#endif
}

/* What this thread writes as an error from here to `cat_core_end_message` is the last message of the program. */
static void cat_core_begin_message(void) {
    cat_restore_before_stop();
#ifdef CAT_NO_CONSOLE
    cat_finish_log();
    cat_message_length = 0;
    /* The number is negative if the errors lead nowhere. */
    cat_is_message = _fileno(stderr) < 0;
#endif
}

static void cat_core_end_message(void) {
#ifdef CAT_NO_CONSOLE
    static int is_shown;
    if (!cat_is_message) return;
    cat_is_message = false;
    /* The program ends after the first message, so another thread waits for that. */
    if (__atomic_exchange_n(&is_shown, 1, __ATOMIC_ACQ_REL)) Sleep(0xFFFFFFFF);
    static wchar_t wide[CAT_MOST_MESSAGE + 1];
    wide[MultiByteToWideChar(65001 /* CP_UTF8 */, 0, cat_message, (int)cat_message_length, wide, CAT_MOST_MESSAGE)] = 0;
    /* The window has a thread of its own. In this one, it would also handle the events of the program's windows, and so call
       code of a program that has stopped. */
    void *thread = CreateThread(NULL, 0, cat_show_message, wide, 0, NULL);
    if (thread) WaitForSingleObject(thread, 0xFFFFFFFF);
#endif
}

static void cat_core_write(cat_string s, bool is_error) {
#ifdef CAT_NO_CONSOLE
    if (is_error && cat_is_message) {
        size_t space = CAT_MOST_MESSAGE - cat_message_length, length = s.len < space ? s.len : space;
        if (length) memcpy(cat_message + cat_message_length, s.ptr, length);
        cat_message_length += length;
    }
    if (_fileno(is_error ? stderr : stdout) < 0) {
        cat_write_log(is_error ? &cat_error_log : &cat_output_log, s);
        return;
    }
#endif
#ifdef CAT_NO_SYSTEM
    if (s.len) cat_platform_write(s.ptr, s.len, is_error);
#else
    fwrite(s.ptr, 1, s.len, is_error ? stderr : stdout);
#endif
}

static cat_string cat_text(const char *text) {
    size_t length = 0;
    while (text[length]) length++;
    return (cat_string){(const uint8_t *)text, length};
}

/* How many messages this thread has begun. There are several if displaying one stops the program too. */
CAT_STATE CAT_EACH_THREAD int cat_panic_count;

/* `where` is a file and a line, or NULL for code of core.cat. */
static void cat_begin_panic(const char *where) {
    if (cat_panic_count++) cat_core_write(cat_text("\n"), true);
    cat_core_begin_message();
#ifndef CAT_NO_SYSTEM
    fflush(stdout);
#endif
#ifdef CAT_DEBUG
    if (!where) where = cat_where;
#endif
    if (where) {
        cat_core_write(cat_text(where), true);
        cat_core_write(cat_text(": "), true);
    }
    cat_core_write(cat_text("stopped: "), true);
}

_Noreturn static void cat_core_end_panic(void) {
    cat_core_write(cat_text("\n"), true);
    cat_core_end_message();
#ifdef CAT_NO_SYSTEM
    cat_platform_stop();
#else
    exit(CAT_STOPPED);
#endif
}

_Noreturn static void cat_panic(const char *where, cat_string message) {
    cat_begin_panic(where);
    cat_core_write(message, true);
    cat_core_end_panic();
}

/* The line of the `panic` or `assert` that calls `core_panic`. */
CAT_STATE CAT_EACH_THREAD const char *cat_panic_where;
static bool cat_core_begin_panic(void) {
    cat_begin_panic(cat_panic_where);
    return cat_panic_count <= 2;
}

_Noreturn static void cat_fail(const char *where, const char *message) { cat_panic(where, cat_text(message)); }

/* Fails with a message in which each `#` stands for one of the numbers. */
_Noreturn static void cat_fail_numbers(const char *where, const char *message, const size_t *numbers) {
    uint8_t text[140];
    size_t n = 0;
    for (const char *p = message; *p; p++) {
        if (*p != '#') {
            text[n++] = *p;
            continue;
        }
        size_t number = *numbers++, unit = 1;
        while (number / unit >= 10) unit *= 10;
        for (; unit; unit /= 10) text[n++] = '0' + number / unit % 10;
    }
    cat_panic(where, (cat_string){text, n});
}

_Noreturn static void cat_fail_index(const char *where, size_t index, size_t length) {
    cat_fail_numbers(where, "index # is out of bounds for the length #", (size_t[]){index, length});
}

_Noreturn static void cat_fail_range(const char *where, size_t start, size_t stop, size_t length) {
    cat_fail_numbers(where, "the range from # to # is out of bounds for the length #", (size_t[]){start, stop, length});
}

/* The address of every value of type (), which has no memory of its own. */
CAT_STATE char cat_nothing;

static bool cat_string_equal(cat_string a, cat_string b) {
    return a.len == b.len && (a.len == 0 || memcmp(a.ptr, b.ptr, a.len) == 0);
}

/* A `dyn` value: the address of a value, and the functions for its type. */
typedef void (*cat_function)(void);
typedef struct {
    char *value;
    const cat_function *table;
} cat_dyn;

/*
 * What a shared function needs to know about its type arguments: sizes and offsets, and functions. The function in a slot
 * takes the dictionary of the slot, the address for its result, and the addresses of its arguments.
 */
typedef struct cat_dictionary {
    const size_t *numbers;
    const struct cat_slot *slots;
} cat_dictionary;
typedef struct cat_slot {
    cat_function code;
    const cat_dictionary *dictionary;
} cat_slot;

/* Memory for a value whose size is known only at runtime. It lasts until the function returns. */
#define cat_storage(size, align) \
    ((char *)(((uintptr_t)__builtin_alloca((size) + (align)) + (align) - 1) & ~(uintptr_t)((align) - 1)))

/* --- The heap --- */

static uint8_t *cat_core_address(size_t align) { return (uint8_t *)align; }

#ifdef CAT_NO_SYSTEM

static uint8_t *cat_core_heap_alloc(size_t size, size_t align) {
    uint8_t *ptr = cat_platform_allocate(size, align);
#ifdef CAT_DEBUG
    /* A recognizable pattern makes it easier to notice memory without a defined value. */
    if (ptr) memset(ptr, 0xAA, size);
#endif
    return ptr;
}
static void cat_core_heap_free(uint8_t *ptr, size_t size) { cat_platform_free(ptr, size); }

#ifdef CAT_DEBUG
/* Watching over the memory takes more of it than such a platform has. */
static void cat_start_heap(void) {}
static bool cat_report_leaks(void) { return false; }
#endif

#else

static uint8_t *cat_plain_alloc(size_t size, size_t align) {
#ifdef _WIN32
    return _aligned_malloc(size, align);
#else
    void *ptr;
    return posix_memalign(&ptr, align < sizeof(void *) ? sizeof(void *) : align, size) == 0 ? ptr : NULL;
#endif
}

static void cat_plain_free(uint8_t *ptr) {
#ifdef _WIN32
    _aligned_free(ptr);
#else
    free(ptr);
#endif
}

#ifndef CAT_DEBUG

static uint8_t *cat_core_heap_alloc(size_t size, size_t align) { return cat_plain_alloc(size, align); }
static void cat_core_heap_free(uint8_t *ptr, size_t size) { cat_plain_free(ptr); }

#else

/*
 * The heap of a debug build. Every allocation has pages of its own, from one large range of addresses. Freeing it takes
 * the memory away but never uses the addresses again, so the processor stops the program at any later access.
 */

enum { CAT_PAGE = 16384 };

/* What is known about the allocation that starts in a page. */
typedef struct {
    uint8_t *ptr;
    size_t size;
    const char *allocated;
    const char *freed; /* NULL while the memory is in use */
    size_t pages;      /* how many pages the next record is away */
} cat_record;

CAT_STATE uint8_t *cat_heap;
CAT_STATE cat_record *cat_records;
CAT_STATE size_t cat_page_count;
CAT_STATE size_t cat_next_page;

#ifdef _WIN32

/* These are declared here because windows.h is large, and defines many short names as macros. */
__declspec(dllimport) void *__stdcall VirtualAlloc(void *, size_t, unsigned long, unsigned long);
__declspec(dllimport) int __stdcall VirtualFree(void *, size_t, unsigned long);
typedef struct {
    unsigned long code, flags;
    void *next, *address;
    unsigned long count;
    uintptr_t information[15];
} cat_exception;
typedef struct {
    cat_exception *exception;
    void *context;
} cat_exception_pointers;
typedef long(__stdcall *cat_exception_filter)(cat_exception_pointers *);
__declspec(dllimport) cat_exception_filter __stdcall SetUnhandledExceptionFilter(cat_exception_filter);

static void *cat_reserve(size_t size) { return VirtualAlloc(NULL, size, 0x2000 /* MEM_RESERVE */, 1 /* PAGE_NOACCESS */); }
static void cat_release(void *ptr, size_t size) { VirtualFree(ptr, 0, 0x8000 /* MEM_RELEASE */); }
static bool cat_commit(void *ptr, size_t size) {
    return VirtualAlloc(ptr, size, 0x1000 /* MEM_COMMIT */, 4 /* PAGE_READWRITE */) != NULL;
}
static void cat_decommit(void *ptr, size_t size) { VirtualFree(ptr, size, 0x4000 /* MEM_DECOMMIT */); }

#else

static void *cat_reserve(size_t size) {
    void *ptr = mmap(NULL, size, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
    if (ptr == MAP_FAILED) return NULL;
#ifdef MADV_NOHUGEPAGE
    /* Most allocations use only the start of their pages, and a huge page would take memory for all of them. */
    madvise(ptr, size, MADV_NOHUGEPAGE);
#endif
    return ptr;
}
static void cat_release(void *ptr, size_t size) { munmap(ptr, size); }
static bool cat_commit(void *ptr, size_t size) {
    /* mprotect needs the start of a page. */
    size_t before = (uintptr_t)ptr % CAT_PAGE;
    return mprotect((char *)ptr - before, size + before, PROT_READ | PROT_WRITE) == 0;
}
static void cat_decommit(void *ptr, size_t size) {
    mmap(ptr, size, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE | MAP_FIXED, -1, 0);
}

#endif

static size_t cat_pages(size_t size) { return (size + CAT_PAGE - 1) / CAT_PAGE; }

/* The page of an address that the heap has given to an allocation at some time, or -1. */
static size_t cat_page_of(const void *address) {
    uintptr_t offset = (uintptr_t)address - (uintptr_t)cat_heap;
    size_t used = __atomic_load_n(&cat_next_page, __ATOMIC_ACQUIRE);
    if (!cat_heap || (uintptr_t)address < (uintptr_t)cat_heap || used > cat_page_count) used = cat_heap ? cat_page_count : 0;
    return (uintptr_t)address >= (uintptr_t)cat_heap && offset / CAT_PAGE < used ? offset / CAT_PAGE : (size_t)-1;
}

/* The allocation that an address was part of, or NULL. A page without a record belongs to an allocation before it. */
static cat_record *cat_record_of(const void *address) {
    size_t page = cat_page_of(address);
    if (page == (size_t)-1) return NULL;
    while (page > 0 && !cat_records[page].ptr) page--;
    return cat_records[page].ptr ? &cat_records[page] : NULL;
}

_Noreturn static void cat_fail_memory(const char *what, const cat_record *record) {
    char text[600];
    int n = snprintf(text, sizeof text, "%s", what);
    if (record && record->allocated) n += snprintf(text + n, sizeof text - n, "; it was allocated at %.200s", record->allocated);
    if (record && record->freed && *record->freed) snprintf(text + n, sizeof text - n, " and freed at %.200s", record->freed);
    cat_fail(NULL, text);
}

static uint8_t *cat_core_heap_alloc(size_t size, size_t align) {
    size_t extra = align > CAT_PAGE ? align / CAT_PAGE : 0;
    if (size > SIZE_MAX / 2 || extra > cat_page_count) return NULL;
    size_t count = cat_pages(size) + extra;
    size_t page = count > cat_page_count ? cat_page_count : __atomic_fetch_add(&cat_next_page, count, __ATOMIC_ACQ_REL);

    /* Without addresses, memory still works, but nothing watches over it. */
    if (page >= cat_page_count || count > cat_page_count - page) return cat_plain_alloc(size, align);

    uint8_t *ptr = (uint8_t *)(((uintptr_t)cat_heap + page * CAT_PAGE + align - 1) & ~(uintptr_t)(align - 1));
#ifdef _WIN32
    size_t committed = size;
#else
    /* Linux limits how many areas with different rights a program can have. Without a gap after each allocation, neighbors share one. */
    size_t committed = cat_pages(size) * CAT_PAGE;
#endif
    if (!cat_commit(ptr, committed) || !cat_commit(&cat_records[page], count * sizeof(cat_record))) {
        if (cat_commit(&cat_records[page], sizeof(cat_record))) cat_records[page].pages = count;
        return NULL;
    }

    /* A recognizable pattern makes it easier to notice memory without a defined value. */
    memset(ptr, 0xAA, size);
    size_t first = cat_page_of(ptr);
    cat_records[page].pages = first - page;
    cat_records[first] = (cat_record){ptr, size, cat_where, NULL, count - (first - page)};
    return ptr;
}

static void cat_core_heap_free(uint8_t *ptr, size_t size) {
    size_t page = cat_page_of(ptr);
    if (page == (size_t)-1) {
        /* The heap ran out of addresses when it allocated this. */
        if (cat_next_page > cat_page_count) return cat_plain_free(ptr);
        cat_fail(NULL, "this memory does not come from the heap");
    }

    cat_record *record = &cat_records[page];
    if (record->ptr != ptr) cat_fail_memory("this is not the start of an allocation", cat_record_of(ptr));
    const char *expected = NULL;
    if (!__atomic_compare_exchange_n(&record->freed, &expected, cat_where ? cat_where : "", false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE))
        cat_fail_memory("this memory was already freed", record);
    if (record->size != size) {
        char text[100];
        snprintf(text, sizeof text, "%llu bytes are freed, but the allocation has %llu", (unsigned long long)size,
                 (unsigned long long)record->size);
        record->freed = NULL;
        cat_fail_memory(text, record);
    }
    cat_decommit(ptr, cat_pages(size) * CAT_PAGE);
}

/* Called when the program used an address that it has no access to. Returns if the heap knows nothing about it. */
static void cat_bad_access(const void *address) {
    if (cat_page_of(address) == (size_t)-1) return;
    cat_record *record = cat_record_of(address);
    if (record && record->freed) cat_fail_memory("this memory was used after it was freed", record);
}

#ifdef _WIN32
static long __stdcall cat_on_exception(cat_exception_pointers *e) {
    if (e->exception->code == 0xC0000005) cat_bad_access((void *)e->exception->information[1]);
    cat_restore_before_stop();
    return 0; /* EXCEPTION_CONTINUE_SEARCH */
}
#else
static void cat_on_signal(int signal_number, siginfo_t *info, void *context) {
    cat_bad_access(info->si_addr);
    cat_restore_before_stop();
    signal(signal_number, SIG_DFL);
}
#endif

static void cat_start_heap(void) {
    /* With 32-bit addresses, more pages would have a size that does not fit in a size_t. */
    for (size_t pages = (size_t)1 << (sizeof(size_t) > 4 ? 30 : 17); pages >= 1024; pages /= 2) {
        cat_heap = cat_reserve(pages * CAT_PAGE);
        cat_records = cat_heap ? cat_reserve(pages * sizeof(cat_record)) : NULL;
        if (cat_records) {
            cat_page_count = pages;
            break;
        }
        if (cat_heap) cat_release(cat_heap, pages * CAT_PAGE);
        cat_heap = NULL;
    }
#ifdef _WIN32
    SetUnhandledExceptionFilter(cat_on_exception);
#else
    struct sigaction action = {0};
    action.sa_sigaction = cat_on_signal;
    action.sa_flags = SA_SIGINFO;
    sigaction(SIGSEGV, &action, NULL);
    sigaction(SIGBUS, &action, NULL);
#endif
}

/* Whether there are leaks. */
static bool cat_report_leaks(void) {
    cat_restore_before_stop();
    enum { MOST = 20 };
    struct { const char *where; size_t count, size; } places[MOST];
    size_t used = cat_next_page < cat_page_count ? cat_next_page : cat_page_count;
    size_t count = 0, others = 0;

    for (size_t page = 0; page < used; page += cat_records[page].pages) {
        cat_record *record = &cat_records[page];
        if (!record->ptr || record->freed) continue;
        const char *where = record->allocated ? record->allocated : "";
        size_t i = 0;
        while (i < count && strcmp(places[i].where, where) != 0) i++;
        if (i == MOST) {
            others++;
            continue;
        }
        if (i == count) {
            places[count].where = where;
            places[count].count = places[count].size = 0;
            count++;
        }
        places[i].count++;
        places[i].size += record->size;
    }

    fflush(stdout);
    char text[100];
    for (size_t i = 0; i < count; i++) {
        cat_core_write(cat_text(places[i].where), true);
        snprintf(text, sizeof text, "%sleaked: %llu %s, %llu bytes in total\n", *places[i].where ? ": " : "",
                 (unsigned long long)places[i].count, places[i].count == 1 ? "allocation" : "allocations",
                 (unsigned long long)places[i].size);
        cat_core_write(cat_text(text), true);
    }
    if (others) {
        snprintf(text, sizeof text, "leaked: %llu allocations in other places\n", (unsigned long long)others);
        cat_core_write(cat_text(text), true);
    }
    return count > 0;
}

#endif
#endif

/* The functions of core.cat that have no body there. */

/* These are macros because they work with several types. */
#define cat_core_atomic_load(ptr, order) __atomic_load_n(ptr, order)
#define cat_core_atomic_store(ptr, value, order) __atomic_store_n(ptr, value, order)
#define cat_core_atomic_swap(ptr, value, order) __atomic_exchange_n(ptr, value, order)
#define cat_core_atomic_add(ptr, amount, order) __atomic_fetch_add(ptr, amount, order)
#define cat_core_atomic_sub(ptr, amount, order) __atomic_fetch_sub(ptr, amount, order)
#define cat_core_volatile_read(ptr) (*(const volatile __typeof__(*(ptr)) *)(ptr))
#define cat_core_volatile_write(ptr, value) (*(volatile __typeof__(*(ptr)) *)(ptr) = (value))
/* If the value is not the expected one, nothing is written, so there is nothing to release. */
#define cat_core_atomic_compare_swap(ptr, expected, value, order)                                              \
    ({                                                                                                         \
        __typeof__(expected) cat_expected = (expected);                                                        \
        __atomic_compare_exchange_n(ptr, &cat_expected, value, false, order,                                   \
                                    (order) == __ATOMIC_RELEASE   ? __ATOMIC_RELAXED                           \
                                    : (order) == __ATOMIC_ACQ_REL ? __ATOMIC_ACQUIRE                           \
                                                                  : (order));                                  \
    })

static uint32_t cat_core_char(uint32_t code) { return code; }

static uint32_t cat_core_count_ones(uint64_t bits) { return (uint32_t)__builtin_popcountll(bits); }
/* The result of these two is undefined for 0. */
static uint32_t cat_core_leading_zeros(uint64_t bits) { return (uint32_t)__builtin_clzll(bits); }
static uint32_t cat_core_trailing_zeros(uint64_t bits) { return (uint32_t)__builtin_ctzll(bits); }
static uint64_t cat_core_swap_bytes(uint64_t bits) { return __builtin_bswap64(bits); }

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

/*
 * A floating-point number as text. The runtime does this itself, because the functions of C need several times the memory
 * that a small computer has for a whole program, and differ between systems in the last digit.
 *
 * Evaluate.fs has its own version for values that are computed during compilation, which must give the same text.
 */

enum { CAT_BEFORE = 36, CAT_AFTER = 120, CAT_BELOW = 9 * CAT_AFTER };

/*
 * All the decimal digits of a number. Each group has nine of them, and the first CAT_BEFORE groups come before the point.
 * Groups before `first` and from `end` are 0. This is enough for every f64, and for the numbers between two of them.
 */
typedef struct {
    uint32_t groups[CAT_BEFORE + CAT_AFTER];
    int first, end;
} cat_decimal;

static const uint32_t cat_powers[] = {1, 10, 100, 1000, 10000, 100000, 1000000, 10000000, 100000000, 1000000000};

/* Computes n * 2^exponent. */
static void cat_expand(cat_decimal *d, uint64_t n, int exponent) {
    const uint32_t size = cat_powers[9];
    d->groups[CAT_BEFORE - 1] = n % size;
    d->groups[CAT_BEFORE - 2] = n / size;
    d->first = CAT_BEFORE - 2;
    d->end = CAT_BEFORE;

    while (exponent > 0) {
        int shift = exponent < 29 ? exponent : 29;
        uint32_t carry = 0;
        for (int i = CAT_BEFORE - 1; i >= d->first; i--) {
            uint64_t group = ((uint64_t)d->groups[i] << shift) + carry;
            d->groups[i] = group % size;
            carry = group / size;
        }
        if (carry) d->groups[--d->first] = carry;
        exponent -= shift;
    }
    while (exponent < 0) {
        int shift = exponent > -9 ? -exponent : 9;
        uint32_t carry = 0;
        for (int i = d->first; i < d->end; i++) {
            uint32_t group = d->groups[i];
            d->groups[i] = (group >> shift) + carry;
            carry = (group & ((1u << shift) - 1)) * (size >> shift);
        }
        if (carry) d->groups[d->end++] = carry;
        while (d->first < d->end - 1 && !d->groups[d->first]) d->first++;
        exponent += shift;
    }
    while (d->first < d->end - 1 && !d->groups[d->first]) d->first++;
}

/* The group with the digit that counts 10^position, and how many digits of the group follow it. */
static int cat_group_of(int position) { return CAT_BEFORE + CAT_AFTER - 1 - (position + CAT_BELOW) / 9; }
static int cat_place_of(int position) { return (position + CAT_BELOW) % 9; }

static int cat_digit(const cat_decimal *d, int position) {
    int i = cat_group_of(position);
    return i < d->first || i >= d->end ? 0 : d->groups[i] / cat_powers[cat_place_of(position)] % 10;
}

/* Whether any digit after a position is not 0. */
static bool cat_has_more(const cat_decimal *d, int position) {
    int i = cat_group_of(position);
    if (i >= d->first && i < d->end && d->groups[i] % cat_powers[cat_place_of(position)]) return true;
    for (i = i < d->first ? d->first : i + 1; i < d->end; i++)
        if (d->groups[i]) return true;
    return false;
}

/* The position of the first digit that is not 0. */
static int cat_top(const cat_decimal *d) {
    int position = (CAT_BEFORE + CAT_AFTER - d->first) * 9 - 1 - CAT_BELOW;
    while (!cat_digit(d, position)) position--;
    return position;
}

/* The digits down to a position as a number. There are at most 20 of them. */
static uint64_t cat_digits_to(const cat_decimal *d, int position) {
    uint64_t n = 0;
    for (int i = position + 19; i >= position; i--) n = n * 10 + cat_digit(d, i);
    return n;
}

/* A number that is `fraction * 2^exponent`. */
typedef struct {
    uint64_t fraction;
    int exponent;
    bool is_negative;
    /* Whether the next smaller number is only half as far away as the next larger one. */
    bool is_power;
} cat_float;

static cat_float cat_parts(uint64_t bits, int fraction_bits, int exponent_bits) {
    uint64_t fraction = bits & (((uint64_t)1 << fraction_bits) - 1);
    int exponent = (bits >> fraction_bits) & ((1 << exponent_bits) - 1);
    cat_float f = {fraction, 1, bits >> (fraction_bits + exponent_bits), fraction == 0 && exponent > 1};
    if (exponent) f.fraction |= (uint64_t)1 << fraction_bits, f.exponent = exponent;
    f.exponent -= fraction_bits + (1 << (exponent_bits - 1)) - 1;
    return f;
}

static cat_float cat_parts_of_f64(double n) {
    uint64_t bits;
    memcpy(&bits, &n, sizeof bits);
    return cat_parts(bits, 52, 11);
}

/* Writes the number with the fewest digits that identify it, such as -1.25 or 1.25e20. */
static cat_string cat_text_float(cat_float f, uint8_t *buffer) {
    char digits[20] = "0";
    int count = 1, exponent = 0;

    if (f.fraction) {
        /* Everything between these two becomes the same number when it is read again. */
        cat_decimal d;
        cat_expand(&d, 4 * f.fraction, f.exponent - 2);
        exponent = cat_top(&d);
        int last = exponent - 18;
        uint64_t exact = cat_digits_to(&d, last);
        bool exact_more = cat_has_more(&d, last);
        cat_expand(&d, 4 * f.fraction - (f.is_power ? 1 : 2), f.exponent - 2);
        uint64_t low = cat_digits_to(&d, last);
        bool low_more = cat_has_more(&d, last);
        cat_expand(&d, 4 * f.fraction + 2, f.exponent - 2);
        uint64_t high = cat_digits_to(&d, last);
        bool high_more = cat_has_more(&d, last);
        /* A number in the middle of two others becomes the one whose fraction is even. */
        bool is_even = f.fraction % 2 == 0;

        uint64_t unit = 1000000000000000000, rounded = 0;
        for (count = 1;; count++, unit /= 10) {
            uint64_t rest = exact % unit;
            rounded = exact / unit;
            if (rest > unit / 2 || (rest == unit / 2 && (exact_more || rounded % 2))) rounded++;
            uint64_t n = rounded * unit;
            /* Below a power of two, the nearest number can be too far away while the next larger one is not. */
            if (n < low || (n == low && (low_more || !is_even))) rounded++, n += unit;
            if (count == 17 || n < high || (n == high && (high_more || is_even))) break;
        }
        /* 9.9 can become 10. */
        if (rounded * unit >= 10000000000000000000u) rounded /= 10, exponent++;
        for (int i = count; i-- > 0; rounded /= 10) digits[i] = '0' + rounded % 10;
        while (count > 1 && digits[count - 1] == '0') count--;
    }

    size_t n = 0;
    if (f.is_negative) buffer[n++] = '-';

    if (exponent < -5 || exponent > 15) {
        buffer[n++] = digits[0];
        buffer[n++] = '.';
        for (int i = 1; i < count; i++) buffer[n++] = digits[i];
        if (count == 1) buffer[n++] = '0';
        buffer[n++] = 'e';
        if (exponent < 0) buffer[n++] = '-', exponent = -exponent;
        if (exponent >= 100) buffer[n++] = '0' + exponent / 100;
        if (exponent >= 10) buffer[n++] = '0' + exponent / 10 % 10;
        buffer[n++] = '0' + exponent % 10;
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
    if (__builtin_isnan(n)) *result = (cat_string){(const uint8_t *)"nan", 3};
    else if (!__builtin_isinf(n)) return false;
    else *result = n < 0 ? (cat_string){(const uint8_t *)"-inf", 4} : (cat_string){(const uint8_t *)"inf", 3};
    return true;
}

static cat_string cat_core_text_f64(double n, uint8_t *buffer) {
    cat_string special;
    return cat_text_special(n, &special) ? special : cat_text_float(cat_parts_of_f64(n), buffer);
}

static cat_string cat_core_text_f32(float n, uint8_t *buffer) {
    cat_string special;
    uint32_t bits;
    memcpy(&bits, &n, sizeof bits);
    return cat_text_special(n, &special) ? special : cat_text_float(cat_parts(bits, 23, 8), buffer);
}

static cat_string cat_core_text_decimals(double n, int32_t decimals, uint8_t *buffer) {
    cat_string special;
    if (cat_text_special(n, &special)) return special;

    cat_float f = cat_parts_of_f64(n);
    cat_decimal d;
    cat_expand(&d, f.fraction, f.exponent);
    int top = f.fraction ? cat_top(&d) : 0;
    if (top < 0) top = 0;

    /* Rounding can need one more digit in front, and the sign comes before it. */
    uint8_t *start = buffer + 2, *end = start;
    for (int i = top; i >= -decimals; i--) {
        if (i == -1) *end++ = '.';
        *end++ = '0' + cat_digit(&d, i);
    }

    int next = cat_digit(&d, -decimals - 1);
    if (next > 5 || (next == 5 && (cat_has_more(&d, -decimals - 1) || end[-1] % 2))) {
        uint8_t *p = end - 1;
        while (p >= start && (*p == '9' || *p == '.')) {
            if (*p == '9') *p = '0';
            p--;
        }
        if (p >= start) ++*p;
        else *--start = '1';
    }
    if (f.is_negative) *--start = '-';
    return (cat_string){start, end - start};
}
