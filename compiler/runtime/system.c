/* What the standard library needs from the operating system. It is part of a program only if the program uses it. */

#include <errno.h>
#include <time.h>

#ifdef _WIN32

__declspec(dllimport) int __stdcall WaitOnAddress(volatile void *, void *, size_t, unsigned long);
__declspec(dllimport) void __stdcall WakeByAddressSingle(void *);
__declspec(dllimport) void __stdcall WakeByAddressAll(void *);
__declspec(dllimport) void *__stdcall CreateThread(void *, size_t, unsigned long(__stdcall *)(void *), void *, unsigned long, unsigned long *);
__declspec(dllimport) int __stdcall CloseHandle(void *);
__declspec(dllimport) unsigned long __stdcall GetCurrentThreadId(void);
__declspec(dllimport) unsigned long __stdcall GetActiveProcessorCount(unsigned short);
__declspec(dllimport) int __stdcall QueryPerformanceCounter(int64_t *);
__declspec(dllimport) int __stdcall QueryPerformanceFrequency(int64_t *);
__declspec(dllimport) void __stdcall Sleep(unsigned long);
__declspec(dllimport) int __stdcall MultiByteToWideChar(unsigned, unsigned long, const char *, int, wchar_t *, int);
__declspec(dllimport) int __stdcall WideCharToMultiByte(unsigned, unsigned long, const wchar_t *, int, char *, int, const char *, int *);
__declspec(dllimport) wchar_t *__stdcall GetCommandLineW(void);
__declspec(dllimport) wchar_t **__stdcall CommandLineToArgvW(const wchar_t *, int *);
__declspec(dllimport) void *__stdcall GetStdHandle(unsigned long);
__declspec(dllimport) int __stdcall GetConsoleMode(void *, unsigned long *);
__declspec(dllimport) int __stdcall ReadConsoleW(void *, void *, unsigned long, unsigned long *, void *);
errno_t rand_s(unsigned *);

static void cat_wait(uint32_t *address, uint32_t old) { WaitOnAddress(address, &old, sizeof old, 0xFFFFFFFF); }
static void cat_wake_one(uint32_t *address) { WakeByAddressSingle(address); }
static void cat_wake_all(uint32_t *address) { WakeByAddressAll(address); }
static uint32_t cat_thread_id(void) { return GetCurrentThreadId(); }

int32_t cat_sys_cpu_count(void) { return (int32_t)GetActiveProcessorCount(0xFFFF); }

int64_t cat_sys_clock(void) {
    int64_t count, frequency;
    QueryPerformanceCounter(&count);
    QueryPerformanceFrequency(&frequency);
    /* The two parts keep the product from overflowing. */
    return count / frequency * 1000000000 + count % frequency * 1000000000 / frequency;
}

void cat_sys_sleep(int64_t nanoseconds) {
    int64_t end = cat_sys_clock() + nanoseconds;
    for (int64_t left = nanoseconds; left > 0; left = end - cat_sys_clock()) {
        int64_t milliseconds = (left + 999999) / 1000000;
        Sleep(milliseconds > 1000000000 ? 1000000000 : (unsigned long)milliseconds);
    }
}

uint64_t cat_sys_random(void) {
    unsigned low = 0, high = 0;
    rand_s(&low);
    rand_s(&high);
    return (uint64_t)high << 32 | low;
}

/* False if the system cannot provide secure numbers. */
bool cat_sys_secure_random(uint64_t *result) {
    unsigned low, high;
    if (rand_s(&low) != 0 || rand_s(&high) != 0) return false;
    *result = (uint64_t)high << 32 | low;
    return true;
}

static FILE *cat_open(const char *path, bool is_for_writing) {
    int length = MultiByteToWideChar(65001 /* CP_UTF8 */, 0, path, -1, NULL, 0);
    wchar_t *wide = malloc((length + 1) * sizeof(wchar_t));
    if (!wide) return NULL;
    wide[0] = 0;
    MultiByteToWideChar(65001, 0, path, -1, wide, length);
    FILE *file = _wfopen(wide, is_for_writing ? L"wb" : L"rb");
    int error = errno;
    free(wide);
    errno = error;
    return file;
}

/* Reads some bytes, and waits until there are any. `count` is 0 at the end of the input. */
static int32_t cat_read_input(uint8_t *buffer, size_t size, size_t *count) {
    void *console = GetStdHandle((unsigned long)-10);
    unsigned long mode;
    if (!GetConsoleMode(console, &mode)) {
        _setmode(0, _O_BINARY);
        int result = _read(0, buffer, size > 65536 ? 65536 : (unsigned)size);
        if (result < 0) return errno ? errno : EIO;
        *count = result;
        return 0;
    }
    /* A console gives UTF-16. The first half of a character can come without the second one. */
    static wchar_t half;
    wchar_t wide[1024];
    while (!*count) {
        unsigned long start = half != 0, length = 0;
        if (start) wide[0] = half;
        half = 0;
        if (!ReadConsoleW(console, wide + start, (size / 3 < 1024 ? size / 3 : 1024) - start, &length, NULL)) return EIO;
        /* Ctrl+Z at the start of a line ends the input. */
        if (!length || wide[start] == 26) return 0;
        length += start;
        if (wide[length - 1] >= 0xD800 && wide[length - 1] < 0xDC00) half = wide[--length];
        if (length) *count = WideCharToMultiByte(65001, 0, wide, length, (char *)buffer, (int)size, NULL, NULL);
    }
    return 0;
}

typedef struct {
    void (*body)(void *);
    void *data;
} cat_thread_start;

static unsigned long __stdcall cat_run_thread(void *argument) {
    cat_thread_start start = *(cat_thread_start *)argument;
    free(argument);
    start.body(start.data);
    return 0;
}

static bool cat_start_thread(cat_thread_start *start) {
    void *thread = CreateThread(NULL, 0, cat_run_thread, start, 0, NULL);
    if (thread) CloseHandle(thread);
    return thread != NULL;
}

/* The arguments that `main` receives are not UTF-8 on Windows. */
const uint8_t *cat_sys_argument(size_t index) {
    static char **arguments;
    static int count;
    if (!arguments) {
        wchar_t **wide = CommandLineToArgvW(GetCommandLineW(), &count);
        arguments = calloc(count + 1, sizeof(char *));
        for (int i = 0; i < count; i++) {
            int length = WideCharToMultiByte(65001, 0, wide[i], -1, NULL, 0, NULL, NULL);
            arguments[i] = malloc(length);
            WideCharToMultiByte(65001, 0, wide[i], -1, arguments[i], length, NULL, NULL);
        }
    }
    return index < (size_t)count ? (const uint8_t *)arguments[index] : NULL;
}

#else

#include <pthread.h>
#include <sys/random.h>
#include <unistd.h>

#ifdef __APPLE__
int __ulock_wait(uint32_t operation, void *address, uint64_t value, uint32_t timeout);
int __ulock_wake(uint32_t operation, void *address, uint64_t value);
static void cat_wait(uint32_t *address, uint32_t old) { __ulock_wait(1, address, old, 0); }
static void cat_wake_one(uint32_t *address) { __ulock_wake(1, address, 0); }
static void cat_wake_all(uint32_t *address) { __ulock_wake(0x101, address, 0); }
#else
#include <linux/futex.h>
#include <sys/syscall.h>
static void cat_wait(uint32_t *address, uint32_t old) { syscall(SYS_futex, address, FUTEX_WAIT_PRIVATE, old, NULL); }
static void cat_wake_one(uint32_t *address) { syscall(SYS_futex, address, FUTEX_WAKE_PRIVATE, 1); }
static void cat_wake_all(uint32_t *address) { syscall(SYS_futex, address, FUTEX_WAKE_PRIVATE, INT32_MAX); }
#endif

/* Reads some bytes, and waits until there are any. `count` is 0 at the end of the input. */
static int32_t cat_read_input(uint8_t *buffer, size_t size, size_t *count) {
    ssize_t result;
    do result = read(0, buffer, size); while (result < 0 && errno == EINTR);
    if (result < 0) return errno;
    *count = result;
    return 0;
}

static uint32_t cat_thread_id(void) {
    static uint32_t last;
    static _Thread_local uint32_t id;
    if (!id) id = __atomic_add_fetch(&last, 1, __ATOMIC_RELAXED);
    return id;
}

int32_t cat_sys_cpu_count(void) { return (int32_t)sysconf(_SC_NPROCESSORS_ONLN); }

int64_t cat_sys_clock(void) {
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (int64_t)now.tv_sec * 1000000000 + now.tv_nsec;
}

void cat_sys_sleep(int64_t nanoseconds) {
    if (nanoseconds <= 0) return;
    struct timespec left = {nanoseconds / 1000000000, nanoseconds % 1000000000};
    while (nanosleep(&left, &left) != 0 && errno == EINTR) {}
}

uint64_t cat_sys_random(void) {
    uint64_t result = (uint64_t)cat_sys_clock();
    FILE *file = fopen("/dev/urandom", "rb");
    if (file) {
        fread(&result, sizeof result, 1, file);
        fclose(file);
    }
    return result;
}

/* False if the system cannot provide secure numbers. */
bool cat_sys_secure_random(uint64_t *result) { return getentropy(result, sizeof *result) == 0; }

static FILE *cat_open(const char *path, bool is_for_writing) { return fopen(path, is_for_writing ? "wb" : "rb"); }

typedef struct {
    void (*body)(void *);
    void *data;
} cat_thread_start;

static void *cat_run_thread(void *argument) {
    cat_thread_start start = *(cat_thread_start *)argument;
    free(argument);
    start.body(start.data);
    return NULL;
}

static bool cat_start_thread(cat_thread_start *start) {
    pthread_t thread;
    if (pthread_create(&thread, NULL, cat_run_thread, start) != 0) return false;
    pthread_detach(thread);
    return true;
}

const uint8_t *cat_sys_argument(size_t index) {
    return index < (size_t)cat_argument_count ? (const uint8_t *)cat_arguments[index] : NULL;
}

#endif

int64_t cat_sys_unix_time(void) { return (int64_t)time(NULL); }

/* --- Files. A result that is not 0 is the error code of the system. --- */

int32_t cat_sys_open(const uint8_t *path, bool is_for_writing, void **file) {
    errno = 0;
    *file = cat_open((const char *)path, is_for_writing);
    return *file ? 0 : errno ? errno : EIO;
}
size_t cat_sys_read(void *file, uint8_t *buffer, size_t size) { return fread(buffer, 1, size, file); }
int32_t cat_sys_read_error(void *file) { return ferror((FILE *)file) ? errno ? errno : EIO : 0; }
int32_t cat_sys_write(void *file, const uint8_t *bytes, size_t size) {
    errno = 0;
    return fwrite(bytes, 1, size, file) == size ? 0 : errno ? errno : EIO;
}
int32_t cat_sys_close(void *file) { return fclose(file) == 0 ? 0 : errno ? errno : EIO; }

/* 1 if there is no such file, 2 if the program is not allowed to use it, and 0 for any other error. */
int32_t cat_sys_error_kind(int32_t error) { return error == ENOENT ? 1 : error == EACCES || error == EPERM ? 2 : 0; }

/* --- Threads --- */

bool cat_sys_start_thread(void (*body)(void *), void *data) {
    cat_thread_start *start = malloc(sizeof *start);
    if (!start) return false;
    *start = (cat_thread_start){body, data};
    if (cat_start_thread(start)) return true;
    free(start);
    return false;
}

/* Returns when the number has probably changed. */
void cat_sys_wait(uint32_t *address, uint32_t old) { cat_wait(address, old); }
void cat_sys_wake_one(uint32_t *address) { cat_wake_one(address); }
void cat_sys_wake_all(uint32_t *address) { cat_wake_all(address); }

bool cat_sys_mutex_is_mine(const uint32_t *owner) { return __atomic_load_n(owner, __ATOMIC_RELAXED) == cat_thread_id(); }

bool cat_sys_mutex_try_lock(uint32_t *state, uint32_t *owner) {
    uint32_t expected = 0;
    if (!__atomic_compare_exchange_n(state, &expected, 1, false, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) return false;
    __atomic_store_n(owner, cat_thread_id(), __ATOMIC_RELAXED);
    return true;
}

void cat_sys_mutex_lock(uint32_t *state, uint32_t *owner) {
    if (cat_sys_mutex_try_lock(state, owner)) return;
    while (__atomic_exchange_n(state, 2, __ATOMIC_ACQUIRE) != 0) cat_wait(state, 2);
    __atomic_store_n(owner, cat_thread_id(), __ATOMIC_RELAXED);
}

void cat_sys_mutex_unlock(uint32_t *state, uint32_t *owner) {
    __atomic_store_n(owner, 0, __ATOMIC_RELAXED);
    if (__atomic_exchange_n(state, 0, __ATOMIC_RELEASE) == 2) cat_wake_one(state);
}

int32_t cat_sys_read_input(uint8_t *buffer, size_t size, size_t *count) {
    /* A question has to be visible before the program waits for the answer. */
    fflush(stdout);
    *count = 0;
    return cat_read_input(buffer, size, count);
}

/* --- The terminal ---
 *
 * The program gets its input as bytes, in the form of the keyboard protocol of kitty. std/terminal.cat decodes them. On
 * Windows, this file writes the events of the console in this form.
 */

enum { CAT_NOT_TERMINAL = -1, CAT_TERMINAL_IN_USE = -2, CAT_INPUT_ENDED = -3 };

/* 1 while a terminal is open. Whoever changes it to 0 restores the terminal, which can happen on any thread. */
static uint32_t cat_terminal_open;

#define CAT_ENTER_SCREEN "\x1b[?1049h\x1b[2J\x1b[H"
#define CAT_LEAVE_SCREEN "\x1b[?2026l\x1b[0m\x1b[?25h\x1b[?1049l"

static void cat_restore_terminal(void);

static void cat_prepare_restoring(void) {
    static bool is_done;
    cat_before_stop = cat_restore_terminal;
    if (!is_done) atexit(cat_restore_terminal);
    is_done = true;
}

#ifdef _WIN32

typedef struct {
    uint16_t type;
    union {
        struct {
            int is_down;
            uint16_t repeat, key, scan;
            wchar_t character;
            unsigned long state;
        } key;
        unsigned long other[4];
    } as;
} cat_console_event;
typedef struct {
    int16_t width, height, cursor_x, cursor_y;
    uint16_t style;
    int16_t left, top, right, bottom, most_x, most_y;
} cat_console_info;

__declspec(dllimport) int __stdcall SetConsoleMode(void *, unsigned long);
__declspec(dllimport) int __stdcall WriteConsoleW(void *, const void *, unsigned long, unsigned long *, void *);
__declspec(dllimport) int __stdcall ReadConsoleInputW(void *, cat_console_event *, unsigned long, unsigned long *);
__declspec(dllimport) int __stdcall GetConsoleScreenBufferInfo(void *, cat_console_info *);
__declspec(dllimport) int __stdcall SetConsoleCtrlHandler(int(__stdcall *)(unsigned long), int);
__declspec(dllimport) unsigned long __stdcall WaitForSingleObject(void *, unsigned long);
__declspec(dllimport) void *__stdcall GetConsoleWindow(void);
__declspec(dllimport) void *__stdcall LoadLibraryA(const char *);
__declspec(dllimport) void *__stdcall GetProcAddress(void *, const char *);

static void *cat_console_in, *cat_console_out;
static unsigned long cat_old_in, cat_old_out;
static size_t cat_columns, cat_rows;
static unsigned(__stdcall *cat_map_key)(unsigned, unsigned);
/* Ctrl+C still ends the program, changes of the size are events, and text can be selected as before. */
#define CAT_CONSOLE_INPUT (0x1 | 0x8 | (cat_old_in & 0xC0))

static int32_t cat_write_terminal(const char *bytes, size_t size) {
    while (size) {
        /* A part must not end inside a character. */
        size_t part = size < 8192 ? size : 8192;
        while (part < size && part > 1 && (bytes[part] & 0xC0) == 0x80) part--;
        wchar_t wide[8192];
        int length = MultiByteToWideChar(65001, 0, bytes, (int)part, wide, 8192);
        for (int done = 0; done < length;) {
            unsigned long count = 0;
            if (!WriteConsoleW(cat_console_out, wide + done, length - done, &count, NULL) || !count) return EIO;
            done += count;
        }
        bytes += part;
        size -= part;
    }
    return 0;
}

static uint32_t cat_uses_pastes, cat_uses_mouse;
/* Codes for the terminal do not contain released keys, so only one of the two is possible. */
static bool cat_uses_releases;

static void cat_restore_terminal(void) {
    if (!__atomic_exchange_n(&cat_terminal_open, 0, __ATOMIC_ACQ_REL)) return;
    if (__atomic_exchange_n(&cat_uses_pastes, 0, __ATOMIC_ACQ_REL)) cat_write_terminal("\x1b[?2004l", 8);
    cat_uses_mouse = 0;
    cat_uses_releases = false;
    cat_write_terminal(CAT_LEAVE_SCREEN, strlen(CAT_LEAVE_SCREEN));
    SetConsoleMode(cat_console_in, cat_old_in);
    SetConsoleMode(cat_console_out, cat_old_out);
}

#ifndef CAT_DEBUG
__declspec(dllimport) void *__stdcall SetUnhandledExceptionFilter(long(__stdcall *)(void *));
static long(__stdcall *cat_other_filter)(void *);
static long __stdcall cat_on_crash(void *exception) {
    cat_restore_terminal();
    return cat_other_filter ? cat_other_filter(exception) : 0;
}
#endif

static int __stdcall cat_on_control(unsigned long event) {
    cat_restore_terminal();
    return 0; /* The next handler ends the program. */
}

int32_t cat_sys_terminal_size(size_t *columns, size_t *rows) {
    cat_console_info info;
    if (!GetConsoleScreenBufferInfo(cat_console_out, &info)) return EIO;
    *columns = info.right - info.left + 1;
    *rows = info.bottom - info.top + 1;
    return 0;
}

int32_t cat_sys_terminal_open(void) {
    if (__atomic_load_n(&cat_terminal_open, __ATOMIC_ACQUIRE)) return CAT_TERMINAL_IN_USE;
    cat_console_in = GetStdHandle((unsigned long)-10);
    cat_console_out = GetStdHandle((unsigned long)-11);
    if (!GetConsoleMode(cat_console_in, &cat_old_in) || !GetConsoleMode(cat_console_out, &cat_old_out)) return CAT_NOT_TERMINAL;
    fflush(stdout);

    if (!cat_map_key) {
        void *user = LoadLibraryA("user32.dll");
        if (user) cat_map_key = (unsigned(__stdcall *)(unsigned, unsigned))GetProcAddress(user, "MapVirtualKeyW");
        SetConsoleCtrlHandler(cat_on_control, 1);
#ifndef CAT_DEBUG
        cat_other_filter = (long(__stdcall *)(void *))SetUnhandledExceptionFilter(cat_on_crash);
#endif
    }
    if (!SetConsoleMode(cat_console_in, CAT_CONSOLE_INPUT)) return EIO;
    /* Without the codes of terminals, a console is too old. */
    if (!SetConsoleMode(cat_console_out, cat_old_out | 0x1 | 0x4)) {
        SetConsoleMode(cat_console_in, cat_old_in);
        return CAT_NOT_TERMINAL;
    }
    __atomic_store_n(&cat_terminal_open, 1, __ATOMIC_RELEASE);
    cat_prepare_restoring();
    int32_t result = cat_write_terminal(CAT_ENTER_SCREEN, strlen(CAT_ENTER_SCREEN));
    if (!result) result = cat_sys_terminal_size(&cat_columns, &cat_rows);
    if (result) cat_restore_terminal();
    return result;
}

/* The number of a key in the protocol of kitty, or 0. The first 12 function keys have none there, so they continue its list. */
static unsigned cat_key_code(unsigned key) {
    static const unsigned moving[] = {57421, 57422, 57424, 57423, 57417, 57419, 57418, 57420};
    if (key == 0x08) return 127;
    if (key == 0x09 || key == 0x0D || key == 0x1B) return key;
    if (key >= 0x21 && key <= 0x28) return moving[key - 0x21];
    if (key == 0x2D || key == 0x2E) return key == 0x2D ? 57425 : 57426;
    if (key >= 0x70 && key <= 0x87) return 57364 + key - 0x70;
    return 0;
}

static bool cat_is_held[256];

/* Writes a key in the form of the protocol, and gives the number of bytes. */
static size_t cat_write_key(cat_console_event *event, uint8_t *buffer, size_t size) {
    static unsigned half;
    unsigned key = event->as.key.key & 0xFF, character = event->as.key.character;
    unsigned long state = event->as.key.state;
    bool is_down = event->as.key.is_down != 0;

    /* A character that was typed as a number with Alt arrives when Alt is released. */
    if (key == 0x12 && !is_down && character) {
        is_down = true;
        key = 0;
        state = 0;
    }
    /* The digits of such a number are no keys of their own. With Num Lock off, they are the arrows and so on, but not enhanced. */
    bool is_number = (key >= 0x60 && key <= 0x69) || (!(state & 0x100) && ((key >= 0x21 && key <= 0x28) || key == 0x2D || key == 0x0C));
    if ((state & 0x1F) == 0x2 && is_number) return 0;
    if (character >= 0xD800 && character < 0xDC00) {
        if (is_down) half = character;
        return 0;
    }
    if (character >= 0xDC00 && character < 0xE000) {
        if (!is_down || !half) return 0;
        character = 0x10000 + ((half - 0xD800) << 10) + (character - 0xDC00);
        half = 0;
        key = 0;
    }

    /* AltGr counts as Ctrl and Alt, but only selects a character. */
    if ((state & 0x9) == 0x9 && character >= 32) state &= ~0xFul;
    unsigned modifiers = ((state & 0x10) != 0) | ((state & 0x3) != 0) << 1 | ((state & 0xC) != 0) << 2;
    unsigned code = cat_key_code(key);
    if (code) {
        character = 0;
    } else {
        /* 0xE7 is a character without a key. */
        if (key && key != 0xE7 && cat_map_key) code = cat_map_key(key, 2) & 0xFFFF;
        if (code >= 'A' && code <= 'Z') code += 32;
        if (code < 32) code = character;
        if (code < 32 || (character < 32 && !(modifiers & 6))) return 0;
    }

    int kind = !is_down ? 3 : key && cat_is_held[key] ? 2 : 1;
    if (key) cat_is_held[key] = is_down;
    int length = character >= 32 ? snprintf((char *)buffer, size, "\x1b[%u;%u:%d;%uu", code, modifiers + 1, kind, character)
                                 : snprintf((char *)buffer, size, "\x1b[%u;%u:%du", code, modifiers + 1, kind);
    return length;
}

static unsigned long cat_held_buttons;

/* The bytes that the longest result of cat_write_mouse needs. */
enum { CAT_MOUSE_SIZE = 128 };

/* Writes what the mouse did in the form that terminals use, and gives the number of bytes. */
static size_t cat_write_mouse(cat_console_event *event, char *buffer) {
    /* The codes for the bits of the buttons: left, right, middle, back, and forward. */
    static const unsigned codes[] = {0, 2, 1, 128, 129};
    static int wheels[2];
    int x = (int16_t)(event->as.other[0] & 0xFFFF), y = (int16_t)(event->as.other[0] >> 16);
    unsigned long buttons = event->as.other[1], state = event->as.other[2], flags = event->as.other[3];
    unsigned modifiers = ((state & 0x10) != 0) << 2 | ((state & 0x3) != 0) << 3 | ((state & 0xC) != 0) << 4;
    size_t length = 0;

    cat_console_info info;
    if (!GetConsoleScreenBufferInfo(cat_console_out, &info)) return 0;
    /* While a button is held, the mouse can leave the window. */
    x = x < info.left ? 1 : x > info.right ? info.right - info.left + 1 : x - info.left + 1;
    y = y < info.top ? 1 : y > info.bottom ? info.bottom - info.top + 1 : y - info.top + 1;

    if (flags & 0xC) {
        bool is_horizontal = (flags & 0x8) != 0;
        int *turned = &wheels[is_horizontal], change = (int16_t)(buttons >> 16);
        if ((change < 0) != (*turned < 0)) *turned = 0;
        *turned += change;
        /* A step is 120, but some wheels report smaller parts. */
        for (int steps = 0; steps < 5 && (*turned >= 120 || *turned <= -120); steps++) {
            unsigned code = is_horizontal ? (*turned > 0 ? 67 : 66) : (*turned > 0 ? 64 : 65);
            *turned += *turned > 0 ? -120 : 120;
            length += snprintf(buffer + length, CAT_MOUSE_SIZE - length, "\x1b[<%u;%d;%dM", code | modifiers, x, y);
        }
        return length;
    }

    buttons &= 0x1F;
    int held = -1;
    for (int i = 0; i < 5; i++) {
        bool is_down = buttons >> i & 1;
        if (is_down && held < 0) held = i;
        if (is_down != (cat_held_buttons >> i & 1))
            length += snprintf(buffer + length, CAT_MOUSE_SIZE - length, "\x1b[<%u;%d;%d%c", codes[i] | modifiers, x, y, is_down ? 'M' : 'm');
    }
    cat_held_buttons = buttons;
    if (flags & 0x1)
        length += snprintf(buffer + length, CAT_MOUSE_SIZE - length, "\x1b[<%u;%d;%dM", 32 | (held < 0 ? 3 : codes[held]) | modifiers, x, y);
    return length;
}

/*
 * Pasted text. The console removes the marks around it, unless it gives the input as codes for terminals, like other systems.
 * Its characters arrive as keys without a number. There is a form of these codes that also contains released keys, but the
 * terminal around the console gets the code that selects it too, and would not return to its own form afterwards.
 */

/* The most bytes that one event can add. */
enum { CAT_EVENT_SIZE = 128 };

/* Writes the character of a key that belongs to a code or to a text. */
static size_t cat_write_character(cat_console_event *event, uint8_t *buffer) {
    static unsigned half;
    unsigned key = event->as.key.key, character = event->as.key.character;
    bool is_down = event->as.key.is_down != 0;
    /* A character that was typed as a number with Alt arrives when Alt is released. */
    if (key == 0x12 ? is_down || !character : !is_down || (key && !character)) return 0;
    if (character >= 0xD800 && character < 0xDC00) {
        half = character;
        return 0;
    }
    if (character >= 0xDC00 && character < 0xE000) {
        if (!half) return 0;
        character = 0x10000 + ((half - 0xD800) << 10) + (character - 0xDC00);
    }
    half = 0;
    if (character < 0x80) {
        buffer[0] = character;
        return 1;
    }
    size_t size = character < 0x800 ? 2 : character < 0x10000 ? 3 : 4;
    for (size_t i = size - 1; i > 0; i--, character >>= 6) buffer[i] = 0x80 | (character & 0x3F);
    buffer[0] = (size == 2 ? 0xC0 : size == 3 ? 0xE0 : 0xF0) | character;
    return size;
}

static bool cat_set_console_input(void) {
    /* A console that selects text with the mouse does not report it. */
    unsigned long mode = cat_uses_mouse ? 0x1 | 0x8 | 0x10 | 0x80 : CAT_CONSOLE_INPUT;
    return SetConsoleMode(cat_console_in, cat_uses_pastes ? mode | 0x200 : mode) != 0;
}

/* The console has no levels, so std/terminal.cat leaves out what the program does not want. */
void cat_sys_terminal_report_mouse(int32_t level) {
    cat_held_buttons = 0;
    cat_uses_mouse = level != 0;
    cat_set_console_input();
}

void cat_sys_terminal_report_pastes(bool is_on) {
    if (cat_uses_releases) return;
    cat_uses_pastes = is_on;
    /* An old console does not have these codes, and still sends the text as keys. */
    if (!cat_set_console_input()) {
        cat_uses_pastes = 0;
        cat_set_console_input();
        return;
    }
    cat_write_terminal(is_on ? "\x1b[?2004h" : "\x1b[?2004l", 8);
}

/* Waits until there are bytes, the size has changed, or the time is over. A negative time is no limit. */
int32_t cat_sys_terminal_read(uint8_t *buffer, size_t size, size_t *count, bool *is_resized, int32_t milliseconds) {
    int64_t end = cat_sys_clock() + (int64_t)milliseconds * 1000000;
    static cat_console_event events[512];
    static unsigned long next, available;
    static unsigned repeats;
    *count = 0;
    *is_resized = false;
    for (;;) {
        /* The rest waits for the next call. */
        if (*count && size - *count < CAT_EVENT_SIZE) return 0;
        if (next == available) {
            int64_t left = milliseconds < 0 ? 0 : (end - cat_sys_clock() + 999999) / 1000000;
            bool has_result = *count || *is_resized;
            unsigned long state = WaitForSingleObject(cat_console_in, has_result ? 0 : milliseconds < 0 ? 0xFFFFFFFF : left > 0 ? (unsigned long)left : 0);
            if (state == 258 /* WAIT_TIMEOUT */) return 0;
            next = available = 0;
            /* A long text has very many events. */
            if (state != 0 || !ReadConsoleInputW(cat_console_in, events, cat_uses_pastes ? 512 : 1, &available)) return has_result ? 0 : CAT_INPUT_ENDED;
            continue;
        }

        cat_console_event *event = &events[next];
        if (event->type == 1) {
            if (!repeats) repeats = event->as.key.repeat ? event->as.key.repeat : 1;
            for (; repeats && (!*count || size - *count >= CAT_EVENT_SIZE); repeats--)
                *count += cat_uses_pastes ? cat_write_character(event, buffer + *count) : cat_write_key(event, buffer + *count, size - *count);
            if (repeats) return 0;
        }
        if (event->type == 2) *count += cat_write_mouse(event, (char *)buffer + *count);
        /* Without the focus, a console does not notice that a key is released. */
        if (event->type == 16) memset(cat_is_held, 0, sizeof cat_is_held);
        if (event->type == 4) {
            size_t columns, rows;
            if (cat_sys_terminal_size(&columns, &rows) == 0 && (columns != cat_columns || rows != cat_rows)) {
                cat_columns = columns;
                cat_rows = rows;
                *is_resized = true;
            }
        }
        next++;
    }
}

/*
 * Whether the terminal reports released keys. Between a program and a terminal that does not, Windows reports that every
 * key is released at once, so only the terminals that are known to do it count.
 */
bool cat_sys_terminal_report_releases(void) {
    if (cat_uses_pastes) return false;
    if (getenv("WT_SESSION")) return cat_uses_releases = true;
    void *user = LoadLibraryA("user32.dll");
    int(__stdcall *class_name)(void *, char *, int) = user ? (int(__stdcall *)(void *, char *, int))GetProcAddress(user, "GetClassNameA") : NULL;
    char name[64] = "";
    return cat_uses_releases = class_name && class_name(GetConsoleWindow(), name, sizeof name) && strcmp(name, "ConsoleWindowClass") == 0;
}

/* 3 if a terminal has exact colors, 2 if it has 256, and 1 if it has 16. */
int32_t cat_sys_terminal_colors(void) { return 3; }

void cat_sys_terminal_close(void) { cat_restore_terminal(); }

#else

#include <poll.h>
#include <signal.h>
#include <sys/ioctl.h>
#include <termios.h>

static struct termios cat_old_settings;
static int cat_signals[] = {SIGINT, SIGTERM, SIGHUP, SIGQUIT, SIGABRT, SIGFPE, SIGILL, SIGSEGV, SIGBUS, SIGWINCH};
enum { CAT_SIGNAL_COUNT = sizeof cat_signals / sizeof *cat_signals };
static struct sigaction cat_old_actions[CAT_SIGNAL_COUNT];

/* A thread reads the input, so that Ctrl+C ends a program that never looks at its input. */
static pthread_t cat_reader;
/* A byte in this pipe wakes the thread: 'r' if the size has changed, and 'q' to end it. */
static int cat_wake_pipe[2];
static pthread_mutex_t cat_input_lock = PTHREAD_MUTEX_INITIALIZER, cat_output_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t cat_input_arrived;

/* The lock protects these. */
static uint8_t *cat_input;
static size_t cat_input_start, cat_input_length, cat_input_capacity;
static bool cat_input_has_ended, cat_size_has_changed;
/* Whether the terminal knows the protocol of kitty: -1 until it has answered. */
static int cat_has_protocol;

/* Used by the handlers of signals too, so it can only call functions that are allowed there. */
static uint32_t cat_uses_protocol, cat_uses_mouse, cat_uses_pastes;
#define CAT_MOUSE_OFF "\x1b[?1003l\x1b[?1002l\x1b[?1000l\x1b[?1006l"

static int32_t cat_write_all(const char *bytes, size_t size) {
    while (size) {
        ssize_t count = write(1, bytes, size);
        if (count < 0 && errno == EAGAIN) {
            struct pollfd out = {1, POLLOUT, 0};
            poll(&out, 1, -1);
        } else if (count < 0 && errno != EINTR) return errno;
        if (count > 0) {
            bytes += count;
            size -= count;
        }
    }
    return 0;
}

static int32_t cat_write_terminal(const char *bytes, size_t size) {
    pthread_mutex_lock(&cat_output_lock);
    int32_t result = cat_write_all(bytes, size);
    pthread_mutex_unlock(&cat_output_lock);
    return result;
}

static void cat_restore_terminal(void) {
    if (!__atomic_exchange_n(&cat_terminal_open, 0, __ATOMIC_ACQ_REL)) return;
    if (__atomic_exchange_n(&cat_uses_protocol, 0, __ATOMIC_ACQ_REL)) cat_write_all("\x1b[<u", 4);
    if (__atomic_exchange_n(&cat_uses_mouse, 0, __ATOMIC_ACQ_REL)) cat_write_all(CAT_MOUSE_OFF, sizeof CAT_MOUSE_OFF - 1);
    if (__atomic_exchange_n(&cat_uses_pastes, 0, __ATOMIC_ACQ_REL)) cat_write_all("\x1b[?2004l", 8);
    cat_write_all(CAT_LEAVE_SCREEN, sizeof CAT_LEAVE_SCREEN - 1);
    tcsetattr(0, TCSAFLUSH, &cat_old_settings);
}

static void cat_on_terminal_signal(int number) {
    int error = errno;
    if (number == SIGWINCH) {
        write(cat_wake_pipe[1], "r", 1);
        errno = error;
        return;
    }
    cat_restore_terminal();
    /* What would have happened without this handler happens now, when the handler returns. */
    for (int i = 0; i < CAT_SIGNAL_COUNT; i++)
        if (cat_signals[i] == number) sigaction(number, &cat_old_actions[i], NULL);
    raise(number);
    errno = error;
}

/* Looks at a control sequence without its first two characters. It can be an answer of the terminal, or Ctrl+C. */
static void cat_check_sequence(const char *text) {
    size_t length = strlen(text);
    char last = text[length - 1];
    if (text[0] == '?' && (last == 'u' || last == 'c')) {
        pthread_mutex_lock(&cat_input_lock);
        bool is_new = cat_has_protocol < 0;
        if (is_new) cat_has_protocol = last == 'u';
        pthread_cond_broadcast(&cat_input_arrived);
        pthread_mutex_unlock(&cat_input_lock);
        if (is_new && last == 'u') {
            __atomic_store_n(&cat_uses_protocol, 1, __ATOMIC_RELEASE);
            cat_write_terminal("\x1b[>1u", 5);
        }
    } else if (last == 'u') {
        /* `99;5u`. With another keyboard layout, 99 can come after a `:`. */
        const char *rest = strchr(text, ';');
        bool is_c = false;
        for (const char *p = text; rest && p < rest; p++)
            if ((p == text || p[-1] == ':') && strncmp(p, "99", 2) == 0 && (p[2] == ':' || p[2] == ';')) is_c = true;
        unsigned long modifiers = rest ? strtoul(rest + 1, NULL, 10) - 1 : 0;
        const char *kind = rest ? strchr(rest, ':') : NULL;
        /* The bits from 64 on are Caps Lock and Num Lock. */
        if (is_c && (modifiers & 63) == 4 && !(kind && kind[1] == '3')) kill(getpid(), SIGINT);
    }
}

/* Keeps a byte for the program, which has the lock. If a program does not read its input, the newest keys are lost, but never a
 * part of a pasted text. */
static void cat_keep_input(uint8_t byte, bool is_pasting) {
    if (cat_input_start + cat_input_length == cat_input_capacity) {
        if (cat_input_start) {
            memmove(cat_input, cat_input + cat_input_start, cat_input_length);
            cat_input_start = 0;
        }
        if (cat_input_length > cat_input_capacity / 2) {
            size_t capacity = cat_input_capacity ? cat_input_capacity * 2 : 65536;
            uint8_t *larger = is_pasting ? realloc(cat_input, capacity) : NULL;
            if (larger) {
                cat_input = larger;
                cat_input_capacity = capacity;
            }
        }
        if (cat_input_length == cat_input_capacity) return;
    }
    cat_input[cat_input_start + cat_input_length++] = byte;
}

static void *cat_read_terminal(void *argument) {
    char sequence[64];
    size_t length = 0;
    /* 1 after an escape character, and 2 inside a control sequence. */
    int state = 0;
    /* How much of `ESC [ 200 ~` or `ESC [ 201 ~` has arrived, and whether a pasted text is between them. */
    size_t mark = 0;
    bool is_start = false, is_pasting = false;
    struct pollfd sources[] = {{0, POLLIN, 0}, {cat_wake_pipe[0], POLLIN, 0}};
    for (;;) {
        if (poll(sources, 2, -1) < 0) {
            if (errno == EINTR) continue;
            return NULL;
        }
        if (sources[1].revents) {
            char why = 'q';
            if (read(cat_wake_pipe[0], &why, 1) < 0 && errno == EINTR) continue;
            if (why == 'q') return NULL;
            pthread_mutex_lock(&cat_input_lock);
            cat_size_has_changed = true;
            pthread_cond_broadcast(&cat_input_arrived);
            pthread_mutex_unlock(&cat_input_lock);
        }
        if (!sources[0].revents) continue;

        uint8_t bytes[1024];
        ssize_t count = read(0, bytes, sizeof bytes);
        if (count < 0 && (errno == EINTR || errno == EAGAIN)) continue;
        pthread_mutex_lock(&cat_input_lock);
        if (count <= 0) {
            cat_input_has_ended = true;
            sources[0].fd = -1;
        }
        for (ssize_t i = 0; i < count; i++) {
            cat_keep_input(bytes[i], is_pasting);
            if (mark == 4 && (bytes[i] == '0' || bytes[i] == '1')) {
                is_start = bytes[i] == '0';
                mark++;
            } else {
                mark = bytes[i] == 27 ? 1 : mark && mark != 4 && bytes[i] == "\x1b[20?~"[mark] ? mark + 1 : 0;
            }
            if (mark == 6) {
                is_pasting = is_start && __atomic_load_n(&cat_uses_pastes, __ATOMIC_ACQUIRE);
                mark = 0;
            }
        }
        pthread_cond_broadcast(&cat_input_arrived);
        pthread_mutex_unlock(&cat_input_lock);

        for (ssize_t i = 0; i < count; i++) {
            if (bytes[i] == 27) {
                state = 1;
            } else if (state == 1) {
                state = bytes[i] == '[' ? 2 : 0;
                length = 0;
            } else if (state == 2) {
                if (length < sizeof sequence - 1) sequence[length++] = bytes[i];
                if (bytes[i] >= 0x40) {
                    sequence[length] = 0;
                    cat_check_sequence(sequence);
                    state = 0;
                }
            }
        }
    }
}

/* Waits for more input, but not after `end` on the clock of cat_sys_clock, which nobody can change. False if the time is over. */
static bool cat_wait_for_input(int64_t end) {
#ifdef __APPLE__
    int64_t left = end - cat_sys_clock();
    if (left <= 0) return false;
    struct timespec time = {left / 1000000000, left % 1000000000};
    return pthread_cond_timedwait_relative_np(&cat_input_arrived, &cat_input_lock, &time) == 0;
#else
    struct timespec time = {end / 1000000000, end % 1000000000};
    return pthread_cond_timedwait(&cat_input_arrived, &cat_input_lock, &time) == 0;
#endif
}

/* Whether the terminal knows the protocol. This waits for its answer, but not for long, because it might never come. */
static bool cat_wait_for_answer(int32_t milliseconds) {
    int64_t end = cat_sys_clock() + (int64_t)milliseconds * 1000000;
    pthread_mutex_lock(&cat_input_lock);
    while (cat_has_protocol < 0 && !cat_input_has_ended && cat_wait_for_input(end)) {}
    bool result = cat_has_protocol == 1;
    pthread_mutex_unlock(&cat_input_lock);
    return result;
}

static void cat_restore_signals(void) {
    for (int i = 0; i < CAT_SIGNAL_COUNT; i++) sigaction(cat_signals[i], &cat_old_actions[i], NULL);
}

int32_t cat_sys_terminal_open(void) {
    if (__atomic_load_n(&cat_terminal_open, __ATOMIC_ACQUIRE)) return CAT_TERMINAL_IN_USE;
    if (!isatty(0) || !isatty(1)) return CAT_NOT_TERMINAL;
    if (tcgetattr(0, &cat_old_settings) != 0 || pipe(cat_wake_pipe) != 0) return errno;
    fflush(stdout);
    static bool is_prepared;
    if (!is_prepared) {
        pthread_condattr_t attributes;
        pthread_condattr_init(&attributes);
#ifndef __APPLE__
        pthread_condattr_setclock(&attributes, CLOCK_MONOTONIC);
#endif
        pthread_cond_init(&cat_input_arrived, &attributes);
        pthread_condattr_destroy(&attributes);
        is_prepared = true;
    }
    if (!cat_input) {
        cat_input = malloc(65536);
        if (!cat_input) return ENOMEM;
        cat_input_capacity = 65536;
    }
    cat_input_start = cat_input_length = 0;
    cat_input_has_ended = cat_size_has_changed = false;
    cat_has_protocol = -1;

    struct termios settings = cat_old_settings;
    settings.c_iflag &= ~(tcflag_t)(BRKINT | ICRNL | INLCR | IGNCR | INPCK | ISTRIP | IXON);
    settings.c_lflag &= ~(tcflag_t)(ECHO | ECHONL | ICANON | IEXTEN);
    settings.c_cc[VMIN] = 1;
    settings.c_cc[VTIME] = 0;
    /* Ctrl+C is the only key that still has a meaning for the system. */
    settings.c_cc[VINTR] = 3;
    settings.c_cc[VQUIT] = settings.c_cc[VSUSP] = _POSIX_VDISABLE;
#ifdef VDSUSP
    settings.c_cc[VDSUSP] = _POSIX_VDISABLE;
#endif
    settings.c_lflag |= ISIG;

    struct sigaction action = {0};
    action.sa_handler = cat_on_terminal_signal;
    action.sa_flags = SA_RESTART;
    sigemptyset(&action.sa_mask);
    for (int i = 0; i < CAT_SIGNAL_COUNT; i++) {
        sigaction(cat_signals[i], &action, &cat_old_actions[i]);
        /* A debug build handles these itself, and restores the terminal. A signal that is ignored stays so. */
        if (cat_signals[i] != SIGWINCH && (cat_old_actions[i].sa_handler != SIG_DFL || cat_old_actions[i].sa_flags & SA_SIGINFO))
            sigaction(cat_signals[i], &cat_old_actions[i], NULL);
    }

    __atomic_store_n(&cat_terminal_open, 1, __ATOMIC_RELEASE);
    cat_prepare_restoring();
    int32_t result = tcsetattr(0, TCSAFLUSH, &settings) == 0 ? 0 : errno;
    if (!result) result = pthread_create(&cat_reader, NULL, cat_read_terminal, NULL);
    if (result) {
        cat_restore_terminal();
        cat_restore_signals();
        close(cat_wake_pipe[0]);
        close(cat_wake_pipe[1]);
        return result;
    }
    /* Every terminal answers the second question, and only one that knows the protocol answers the first. */
    return cat_write_terminal(CAT_ENTER_SCREEN "\x1b[?u\x1b[c", sizeof CAT_ENTER_SCREEN - 1 + 7);
}

void cat_sys_terminal_close(void) {
    if (!__atomic_load_n(&cat_terminal_open, __ATOMIC_ACQUIRE)) return;
    /* An answer that arrives later would appear as text. */
    cat_wait_for_answer(200);
    write(cat_wake_pipe[1], "q", 1);
    pthread_join(cat_reader, NULL);
    cat_restore_terminal();
    cat_restore_signals();
    close(cat_wake_pipe[0]);
    close(cat_wake_pipe[1]);
}

int32_t cat_sys_terminal_size(size_t *columns, size_t *rows) {
    struct winsize size;
    if (ioctl(1, TIOCGWINSZ, &size) != 0) return errno;
    /* A terminal that does not know its size gives 0. */
    *columns = size.ws_col ? size.ws_col : 80;
    *rows = size.ws_row ? size.ws_row : 24;
    return 0;
}

/* Waits until there are bytes, the size has changed, or the time is over. A negative time is no limit. */
int32_t cat_sys_terminal_read(uint8_t *buffer, size_t size, size_t *count, bool *is_resized, int32_t milliseconds) {
    int64_t end = cat_sys_clock() + (int64_t)milliseconds * 1000000;
    pthread_mutex_lock(&cat_input_lock);
    while (!cat_input_length && !cat_size_has_changed && !cat_input_has_ended) {
        if (milliseconds < 0) pthread_cond_wait(&cat_input_arrived, &cat_input_lock);
        else if (!cat_wait_for_input(end)) break;
    }
    *is_resized = cat_size_has_changed;
    cat_size_has_changed = false;
    *count = cat_input_length < size ? cat_input_length : size;
    memcpy(buffer, cat_input + cat_input_start, *count);
    cat_input_length -= *count;
    cat_input_start = cat_input_length ? cat_input_start + *count : 0;
    int32_t result = !*count && !*is_resized && cat_input_has_ended ? CAT_INPUT_ENDED : 0;
    pthread_mutex_unlock(&cat_input_lock);
    return result;
}

bool cat_sys_terminal_report_releases(void) {
    if (!cat_wait_for_answer(1000)) return false;
    /* 31 are all abilities of the protocol. Only with them are released letters reported. */
    return cat_write_terminal("\x1b[=31;1u", 8) == 0;
}

/* 1 for the buttons, 2 also for movement while one is held, 3 for every movement, and 0 for nothing. */
void cat_sys_terminal_report_mouse(int32_t level) {
    static const char *const codes[] = {
        CAT_MOUSE_OFF,
        CAT_MOUSE_OFF "\x1b[?1000h\x1b[?1006h",
        CAT_MOUSE_OFF "\x1b[?1002h\x1b[?1006h",
        CAT_MOUSE_OFF "\x1b[?1003h\x1b[?1006h",
    };
    if (level) __atomic_store_n(&cat_uses_mouse, 1, __ATOMIC_RELEASE);
    cat_write_terminal(codes[level], strlen(codes[level]));
    if (!level) __atomic_store_n(&cat_uses_mouse, 0, __ATOMIC_RELEASE);
}

void cat_sys_terminal_report_pastes(bool is_on) {
    if (is_on) __atomic_store_n(&cat_uses_pastes, 1, __ATOMIC_RELEASE);
    cat_write_terminal(is_on ? "\x1b[?2004h" : "\x1b[?2004l", 8);
    if (!is_on) __atomic_store_n(&cat_uses_pastes, 0, __ATOMIC_RELEASE);
}

/* 3 if a terminal has exact colors, 2 if it has 256, and 1 if it has 16. */
int32_t cat_sys_terminal_colors(void) {
    static const char *const exact[] = {"kitty", "ghostty", "alacritty", "wezterm", "foot", "contour", "direct"};
    const char *colors = getenv("COLORTERM"), *name = getenv("TERM");
    if (colors && (strcmp(colors, "truecolor") == 0 || strcmp(colors, "24bit") == 0)) return 3;
    /* Windows Terminal, which Linux programs can run in. */
    if (getenv("WT_SESSION")) return 3;
    if (!name) return 1;
    for (size_t i = 0; i < sizeof exact / sizeof *exact; i++)
        if (strstr(name, exact[i])) return 3;
    return strstr(name, "256color") ? 2 : 1;
}

#endif

int32_t cat_sys_terminal_write(const uint8_t *bytes, size_t size) { return cat_write_terminal((const char *)bytes, size); }
