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
