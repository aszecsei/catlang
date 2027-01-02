/* What the standard library needs from the operating system. It is part of a program only if the program uses it. */

#include <errno.h>
#include <time.h>

#ifdef _WIN32

__declspec(dllimport) int __stdcall WaitOnAddress(volatile void *, void *, size_t, unsigned long);
__declspec(dllimport) void __stdcall WakeByAddressSingle(void *);
__declspec(dllimport) void __stdcall WakeByAddressAll(void *);
__declspec(dllimport) void *__stdcall CreateThread(void *, size_t, unsigned long(__stdcall *)(void *), void *, unsigned long, unsigned long *);
__declspec(dllimport) int __stdcall CloseHandle(void *);
__declspec(dllimport) unsigned long __stdcall WaitForSingleObject(void *, unsigned long);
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
__declspec(dllimport) void *__stdcall CreateFileW(const wchar_t *, unsigned long, unsigned long, void *, unsigned long, unsigned long, void *);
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

/* Opens a file for reading. Unlike `_wfopen`, this lets other programs replace the file or delete it in the meantime. */
static FILE *cat_open_shared(const wchar_t *path) {
    void *handle = CreateFileW(path, 0x80000000 /* GENERIC_READ */, 7 /* share everything */, NULL, 3 /* OPEN_EXISTING */, 0x80, NULL);
    /* The function of C knows the number of every error. */
    if (handle == (void *)(intptr_t)-1) return _wfopen(path, L"rb");
    int number = _open_osfhandle((intptr_t)handle, _O_RDONLY | _O_BINARY);
    if (number < 0) {
        CloseHandle(handle);
        return NULL;
    }
    FILE *file = _fdopen(number, "rb");
    if (!file) _close(number);
    return file;
}

static FILE *cat_open(const char *path, bool is_for_writing) {
    int length = MultiByteToWideChar(65001 /* CP_UTF8 */, 0, path, -1, NULL, 0);
    wchar_t *wide = malloc((length + 1) * sizeof(wchar_t));
    if (!wide) return NULL;
    wide[0] = 0;
    MultiByteToWideChar(65001, 0, path, -1, wide, length);
    FILE *file = is_for_writing ? _wfopen(wide, L"wb") : cat_open_shared(wide);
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

static bool cat_start_thread(cat_thread_start *start, size_t stack_size, void **handle) {
    /* The size is what the stack can grow to. Without the flag, Windows would reserve this much memory at once. */
    *handle = CreateThread(NULL, stack_size, cat_run_thread, start, stack_size ? 0x10000 : 0, NULL);
    return *handle != NULL;
}

/* If a program ends while Windows is still removing one of its threads, it can hang in ExitProcess, so `join` waits for that. */
static void cat_end_thread(void *handle, bool waits) {
    if (waits) WaitForSingleObject(handle, 0xFFFFFFFF);
    CloseHandle(handle);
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

#include <limits.h>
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

static bool cat_start_thread(cat_thread_start *start, size_t stack_size, void **handle) {
    *handle = NULL;
    pthread_attr_t attributes;
    if (pthread_attr_init(&attributes) != 0) return false;
    int error = pthread_attr_setdetachstate(&attributes, PTHREAD_CREATE_DETACHED);
    if (stack_size) {
        /* macOS accepts only whole pages, and every system has a smallest size. */
        size_t page = (size_t)sysconf(_SC_PAGESIZE), smallest = (size_t)PTHREAD_STACK_MIN;
        if (stack_size < smallest) stack_size = smallest;
        if (stack_size > SIZE_MAX - page) error = ENOMEM;
        else stack_size = (stack_size + page - 1) / page * page;
        if (!error) error = pthread_attr_setstacksize(&attributes, stack_size);
    }
    pthread_t thread;
    if (!error) error = pthread_create(&thread, &attributes, cat_run_thread, start);
    pthread_attr_destroy(&attributes);
    return error == 0;
}

/* The thread is detached from the start, and a program can end at any time. */
static void cat_end_thread(void *handle, bool waits) {
    (void)handle;
    (void)waits;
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
/* Reads from a place in a file, which can be farther than its end. */
int32_t cat_sys_read_at(void *file, uint64_t position, uint8_t *buffer, size_t size, size_t *count) {
    *count = 0;
    errno = 0;
    clearerr(file);
#ifdef _WIN32
    if (position > INT64_MAX || _fseeki64(file, (int64_t)position, SEEK_SET) != 0) return errno ? errno : EINVAL;
#else
    if (position > INT64_MAX || fseeko(file, (off_t)position, SEEK_SET) != 0) return errno ? errno : EINVAL;
#endif
    *count = fread(buffer, 1, size, file);
    return ferror((FILE *)file) ? errno ? errno : EIO : 0;
}
int32_t cat_sys_read_error(void *file) { return ferror((FILE *)file) ? errno ? errno : EIO : 0; }
int32_t cat_sys_write(void *file, const uint8_t *bytes, size_t size) {
    errno = 0;
    return fwrite(bytes, 1, size, file) == size ? 0 : errno ? errno : EIO;
}
int32_t cat_sys_close(void *file) { return fclose(file) == 0 ? 0 : errno ? errno : EIO; }

/* 1 if there is no such file, 2 if the program is not allowed to use it, and 0 for any other error. */
int32_t cat_sys_error_kind(int32_t error) { return error == ENOENT ? 1 : error == EACCES || error == EPERM ? 2 : 0; }

/* --- Threads --- */

/* A stack size of 0 is the one that the system chooses. */
bool cat_sys_start_thread(void (*body)(void *), void *data, size_t stack_size, void **handle) {
    cat_thread_start *start = malloc(sizeof *start);
    if (!start) return false;
    *start = (cat_thread_start){body, data};
    if (cat_start_thread(start, stack_size, handle)) return true;
    free(start);
    return false;
}
/* Every thread that was started needs one call. `waits` is for a thread whose work is done. */
void cat_sys_end_thread(void *handle, bool waits) { cat_end_thread(handle, waits); }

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

/* --- Folders, paths, and the environment ---
 *
 * Memory that a function gives to its caller is freed with `cat_sys_free`.
 */

void cat_sys_free(uint8_t *memory) { free(memory); }

typedef struct {
    uint8_t *bytes;
    size_t length, capacity;
    bool has_failed;
} cat_buffer;

/* The start of `size` more bytes, or NULL without enough memory. */
static uint8_t *cat_extend(cat_buffer *buffer, size_t size) {
    if (buffer->has_failed) return NULL;
    if (buffer->capacity - buffer->length < size) {
        size_t capacity = buffer->capacity * 2 + size + 256;
        uint8_t *bytes = realloc(buffer->bytes, capacity);
        if (!bytes) {
            buffer->has_failed = true;
            return NULL;
        }
        buffer->bytes = bytes;
        buffer->capacity = capacity;
    }
    buffer->length += size;
    return buffer->bytes + buffer->length - size;
}
static void cat_append(cat_buffer *buffer, const void *bytes, size_t size) {
    uint8_t *place = cat_extend(buffer, size);
    if (place) memcpy(place, bytes, size);
}
static void cat_append_byte(cat_buffer *buffer, uint8_t byte) { cat_append(buffer, &byte, 1); }

#ifdef _WIN32

#include <direct.h>

typedef struct {
    uint32_t attributes, times[6], size[2], tag, reserved;
    wchar_t name[260], short_name[14];
} cat_find_data;

typedef struct {
    uint32_t attributes, created[2], accessed[2], changed[2], volume, size_high, size_low, links, index[2];
} cat_file_data;
typedef struct {
    uintptr_t internal[2];
    uint32_t offset[2];
    void *event;
} cat_overlapped;

__declspec(dllimport) unsigned long __stdcall GetLastError(void);
__declspec(dllimport) void __stdcall SetLastError(unsigned long);
__declspec(dllimport) uint32_t __stdcall GetFileAttributesW(const wchar_t *);
__declspec(dllimport) int __stdcall MoveFileExW(const wchar_t *, const wchar_t *, unsigned long);
__declspec(dllimport) int __stdcall GetFileInformationByHandle(void *, cat_file_data *);
__declspec(dllimport) int __stdcall SetFileInformationByHandle(void *, int, void *, unsigned long);
__declspec(dllimport) int __stdcall LockFileEx(void *, unsigned long, unsigned long, unsigned long, unsigned long, cat_overlapped *);
__declspec(dllimport) void *__stdcall FindFirstFileW(const wchar_t *, cat_find_data *);
__declspec(dllimport) int __stdcall FindNextFileW(void *, cat_find_data *);
__declspec(dllimport) int __stdcall FindClose(void *);
__declspec(dllimport) unsigned long __stdcall GetFullPathNameW(const wchar_t *, unsigned long, wchar_t *, wchar_t **);
__declspec(dllimport) unsigned long __stdcall GetTempPathW(unsigned long, wchar_t *);
__declspec(dllimport) unsigned long __stdcall GetEnvironmentVariableW(const wchar_t *, wchar_t *, unsigned long);

#define CAT_NO_HANDLE ((void *)(intptr_t)-1)

/* The number that C uses for the last error of Windows. */
static int32_t cat_last_error(void) {
    switch (GetLastError()) {
        case 2: case 3: case 123: return ENOENT;  /* no such file, no such folder, not a name */
        case 5: case 32: return EACCES;           /* denied, or in use by another program */
        case 8: case 14: return ENOMEM;
        case 17: return EXDEV;                    /* on another disk */
        case 267: return ENOTDIR;
        default: return EIO;
    }
}

static wchar_t *cat_to_wide(const char *text) {
    int length = MultiByteToWideChar(65001, 0, text, -1, NULL, 0);
    wchar_t *wide = calloc((size_t)length + 1, sizeof(wchar_t));
    if (wide) MultiByteToWideChar(65001, 0, text, -1, wide, length);
    return wide;
}
static uint8_t *cat_from_wide(const wchar_t *wide) {
    int length = WideCharToMultiByte(65001, 0, wide, -1, NULL, 0, NULL, NULL);
    uint8_t *text = calloc((size_t)length + 1, 1);
    if (text) WideCharToMultiByte(65001, 0, wide, -1, (char *)text, length, NULL, NULL);
    return text;
}

int32_t cat_sys_path_kind(const uint8_t *path) {
    wchar_t *wide = cat_to_wide((const char *)path);
    if (!wide) return 0;
    uint32_t attributes = GetFileAttributesW(wide);
    free(wide);
    return attributes == UINT32_MAX ? 0 : attributes & 0x10 ? 2 : 1;
}

static int32_t cat_change(const uint8_t *path, int (*change)(const wchar_t *)) {
    wchar_t *wide = cat_to_wide((const char *)path);
    if (!wide) return ENOMEM;
    int32_t error = change(wide) == 0 ? 0 : errno ? errno : EIO;
    free(wide);
    return error;
}
int32_t cat_sys_create_folder(const uint8_t *path) { return cat_change(path, _wmkdir); }
int32_t cat_sys_delete_file(const uint8_t *path) { return cat_change(path, _wunlink); }
int32_t cat_sys_delete_folder(const uint8_t *path) { return cat_change(path, _wrmdir); }

/* Replaces a file even while programs read it, if they opened it as `cat_open_shared` does. They keep the old contents. Only
   Windows 10 and later can do this, and not on every disk. */
static bool cat_rename_open(const wchar_t *from, const wchar_t *to) {
    typedef struct {
        uint32_t flags;
        void *root;
        uint32_t size;
        wchar_t name[1];
    } cat_new_name;
    unsigned long length = GetFullPathNameW(to, 0, NULL, NULL);
    cat_new_name *name = length ? calloc(1, sizeof *name + length * sizeof(wchar_t)) : NULL;
    if (!name) return false;
    unsigned long written = GetFullPathNameW(to, length, name->name, NULL);
    name->flags = 3; /* replace the file, as POSIX describes it */
    name->size = written * sizeof(wchar_t);
    void *file = written && written < length ? CreateFileW(from, 0x110000 /* DELETE, SYNCHRONIZE */, 7, NULL, 3, 0x200000 /* not what a link leads to */, NULL) : CAT_NO_HANDLE;
    bool is_done = file != CAT_NO_HANDLE
        && SetFileInformationByHandle(file, 22 /* FileRenameInfoEx */, name, (unsigned long)(sizeof *name + length * sizeof(wchar_t)));
    if (file != CAT_NO_HANDLE) CloseHandle(file);
    free(name);
    return is_done;
}

static int32_t cat_rename(const uint8_t *from, const uint8_t *to) {
    wchar_t *wide_from = cat_to_wide((const char *)from), *wide_to = cat_to_wide((const char *)to);
    int32_t error = !wide_from || !wide_to ? ENOMEM : cat_rename_open(wide_from, wide_to) ? 0
        : MoveFileExW(wide_from, wide_to, 1 /* MOVEFILE_REPLACE_EXISTING */) ? 0 : cat_last_error();
    free(wide_from);
    free(wide_to);
    return error;
}

int32_t cat_sys_file_info(const uint8_t *path, uint64_t *size, int64_t *changed) {
    wchar_t *wide = cat_to_wide((const char *)path);
    if (!wide) return ENOMEM;
    /* Opening the file follows links. The flag 0x02000000 lets it open a folder too, which gives a better error. */
    void *file = CreateFileW(wide, 0x80 /* FILE_READ_ATTRIBUTES */, 7, NULL, 3, 0x02000000, NULL);
    int32_t error = file == CAT_NO_HANDLE ? cat_last_error() : 0;
    free(wide);
    if (error) return error;
    cat_file_data data;
    if (!GetFileInformationByHandle(file, &data)) error = cat_last_error();
    else if (data.attributes & 0x10) error = EISDIR;
    CloseHandle(file);
    if (error) return error;
    *size = (uint64_t)data.size_high << 32 | data.size_low;
    /* Windows counts steps of 100 nanoseconds since 1601. */
    *changed = ((int64_t)((uint64_t)data.changed[1] << 32 | data.changed[0]) - 116444736000000000) * 100;
    return 0;
}

int32_t cat_sys_lock_file(const uint8_t *path, bool waits, intptr_t *lock) {
    *lock = -1;
    wchar_t *wide = cat_to_wide((const char *)path);
    if (!wide) return ENOMEM;
    void *file = CreateFileW(wide, 0xC0000000 /* read and write */, 7, NULL, 4 /* OPEN_ALWAYS */, 0x80, NULL);
    int32_t error = file == CAT_NO_HANDLE ? cat_last_error() : 0;
    free(wide);
    if (error) return error;
    cat_overlapped start = {0};
    if (LockFileEx(file, waits ? 2 : 3 /* exclusive, and at once */, 0, 1, 0, &start)) {
        *lock = (intptr_t)file;
        return 0;
    }
    /* 33: another one holds the lock. */
    error = !waits && GetLastError() == 33 ? 0 : cat_last_error();
    CloseHandle(file);
    return error;
}
void cat_sys_unlock_file(intptr_t lock) { CloseHandle((void *)lock); }

int32_t cat_sys_read_folder(const uint8_t *path, uint8_t **entries, size_t *length) {
    if (!*path) return ENOENT;
    size_t size = strlen((const char *)path);
    char *pattern = malloc(size + 3);
    if (!pattern) return ENOMEM;
    memcpy(pattern, path, size);
    char last = pattern[size - 1];
    strcpy(pattern + size, last == '/' || last == '\\' || last == ':' ? "*" : "\\*");
    wchar_t *wide = cat_to_wide(pattern);
    free(pattern);
    if (!wide) return ENOMEM;

    cat_find_data found;
    void *search = FindFirstFileW(wide, &found);
    unsigned long error = GetLastError();
    free(wide);
    if (search == CAT_NO_HANDLE) {
        /* An empty drive does not even contain `.`. If the folder is missing, the number is a different one. */
        if (error == 2) return 0;
        SetLastError(error);
        return cat_last_error();
    }
    cat_buffer buffer = {0};
    do {
        if (!wcscmp(found.name, L".") || !wcscmp(found.name, L"..")) continue;
        /* Only a symbolic link and a junction are links. Cloud storage uses the same attribute for other things. */
        bool is_link = found.attributes & 0x400 && (found.tag == 0xA000000C || found.tag == 0xA0000003);
        uint8_t *name = cat_from_wide(found.name);
        if (!name) buffer.has_failed = true;
        cat_append_byte(&buffer, (found.attributes & 0x10 ? 1 : 0) | (is_link ? 2 : 0));
        if (name) cat_append(&buffer, name, strlen((char *)name) + 1);
        free(name);
    } while (FindNextFileW(search, &found));
    int32_t result = GetLastError() == 18 /* no more files */ ? 0 : cat_last_error();
    FindClose(search);
    if (buffer.has_failed) result = ENOMEM;
    if (result) {
        free(buffer.bytes);
        return result;
    }
    *entries = buffer.bytes;
    *length = buffer.length;
    return 0;
}

int32_t cat_sys_full_path(const uint8_t *path, uint8_t **result) {
    if (!*path) return ENOENT;
    wchar_t *wide = cat_to_wide((const char *)path);
    if (!wide) return ENOMEM;
    unsigned long size = GetFullPathNameW(wide, 0, NULL, NULL);
    wchar_t *full = size ? calloc((size_t)size + 1, sizeof(wchar_t)) : NULL;
    int32_t error = !size ? cat_last_error() : !full ? ENOMEM : 0;
    if (!error) {
        unsigned long length = GetFullPathNameW(wide, size, full, NULL);
        if (!length || length >= size) error = EIO;
    }
    if (!error && !(*result = cat_from_wide(full))) error = ENOMEM;
    free(full);
    free(wide);
    return error;
}

int32_t cat_sys_temp_folder(uint8_t **result) {
    wchar_t folder[262];
    unsigned long length = GetTempPathW(262, folder);
    if (!length || length >= 262) return EIO;
    if (length > 3 && folder[length - 1] == '\\') folder[length - 1] = 0;
    return (*result = cat_from_wide(folder)) ? 0 : ENOMEM;
}

int32_t cat_sys_variable(const uint8_t *name, uint8_t **result) {
    wchar_t *wide = cat_to_wide((const char *)name), *value = NULL;
    if (!wide) return ENOMEM;
    /* Another thread can make the value longer between the two calls. */
    unsigned long size = 0, length;
    int32_t error = 0;
    while (true) {
        SetLastError(0);
        length = GetEnvironmentVariableW(wide, value, size);
        if (!length && GetLastError()) error = ENOENT;
        if (error || (value && length < size)) break;
        size = length + 1;
        free(value);
        if (!(value = calloc(size, sizeof(wchar_t)))) error = ENOMEM;
        if (error) break;
    }
    if (!error && !(*result = cat_from_wide(value))) error = ENOMEM;
    free(value);
    free(wide);
    return error;
}

#else

#include <dirent.h>
#include <fcntl.h>
#include <sys/file.h>
#include <sys/stat.h>

int32_t cat_sys_path_kind(const uint8_t *path) {
    struct stat found;
    return stat((const char *)path, &found) != 0 ? 0 : S_ISDIR(found.st_mode) ? 2 : 1;
}
int32_t cat_sys_create_folder(const uint8_t *path) { return mkdir((const char *)path, 0777) == 0 ? 0 : errno; }
int32_t cat_sys_delete_file(const uint8_t *path) { return unlink((const char *)path) == 0 ? 0 : errno; }
int32_t cat_sys_delete_folder(const uint8_t *path) { return rmdir((const char *)path) == 0 ? 0 : errno; }
static int32_t cat_rename(const uint8_t *from, const uint8_t *to) {
    return rename((const char *)from, (const char *)to) == 0 ? 0 : errno;
}

int32_t cat_sys_file_info(const uint8_t *path, uint64_t *size, int64_t *changed) {
    struct stat found;
    if (stat((const char *)path, &found) != 0) return errno;
    if (S_ISDIR(found.st_mode)) return EISDIR;
#ifdef __APPLE__
    struct timespec time = found.st_mtimespec;
#else
    struct timespec time = found.st_mtim;
#endif
    *size = (uint64_t)found.st_size;
    *changed = (int64_t)time.tv_sec * 1000000000 + time.tv_nsec;
    return 0;
}

/* The lock belongs to the open file and not to the process, so threads can exclude each other too. */
int32_t cat_sys_lock_file(const uint8_t *path, bool waits, intptr_t *lock) {
    *lock = -1;
    int file = open((const char *)path, O_RDWR | O_CREAT | O_CLOEXEC, 0666);
    if (file < 0) return errno;
    int result;
    do result = flock(file, waits ? LOCK_EX : LOCK_EX | LOCK_NB); while (result != 0 && errno == EINTR);
    if (result == 0) {
        *lock = file;
        return 0;
    }
    int32_t error = !waits && errno == EWOULDBLOCK ? 0 : errno;
    close(file);
    return error;
}
void cat_sys_unlock_file(intptr_t lock) { close((int)lock); }

int32_t cat_sys_read_folder(const uint8_t *path, uint8_t **entries, size_t *length) {
    DIR *folder = opendir((const char *)path);
    if (!folder) return errno;
    cat_buffer buffer = {0};
    int32_t error = 0;
    while (true) {
        errno = 0;
        struct dirent *entry = readdir(folder);
        if (!entry) {
            error = errno;
            break;
        }
        if (!strcmp(entry->d_name, ".") || !strcmp(entry->d_name, "..")) continue;
        struct stat found, target;
        /* It can have been deleted in the meantime. */
        if (fstatat(dirfd(folder), entry->d_name, &found, AT_SYMLINK_NOFOLLOW) != 0) continue;
        bool is_link = S_ISLNK(found.st_mode), is_folder = S_ISDIR(found.st_mode);
        if (is_link) is_folder = fstatat(dirfd(folder), entry->d_name, &target, 0) == 0 && S_ISDIR(target.st_mode);
        cat_append_byte(&buffer, (is_folder ? 1 : 0) | (is_link ? 2 : 0));
        cat_append(&buffer, entry->d_name, strlen(entry->d_name) + 1);
    }
    closedir(folder);
    if (buffer.has_failed) error = ENOMEM;
    if (error) {
        free(buffer.bytes);
        return error;
    }
    *entries = buffer.bytes;
    *length = buffer.length;
    return 0;
}

/* This does not follow links, so it also works for a file that does not exist yet. */
int32_t cat_sys_full_path(const uint8_t *path, uint8_t **result) {
    if (!*path) return ENOENT;
    char *current = NULL;
    if (*path != '/' && !(current = getcwd(NULL, 0))) return errno;
    char *full = malloc((current ? strlen(current) : 0) + strlen((const char *)path) + 3);
    if (!full) {
        free(current);
        return ENOMEM;
    }
    size_t length = 0;
    const char *parts[] = {current ? current : "", (const char *)path};
    for (int i = 0; i < 2; i++) {
        for (const char *name = parts[i]; *name;) {
            size_t size = strcspn(name, "/");
            if (size == 2 && name[0] == '.' && name[1] == '.') {
                while (length && full[--length] != '/') {}
            } else if (size && !(size == 1 && name[0] == '.')) {
                full[length++] = '/';
                memcpy(full + length, name, size);
                length += size;
            }
            name += size;
            if (*name) name++;
        }
    }
    if (!length) full[length++] = '/';
    full[length] = 0;
    free(current);
    *result = (uint8_t *)full;
    return 0;
}

static int32_t cat_copy(const char *text, uint8_t **result) { return (*result = (uint8_t *)strdup(text)) ? 0 : ENOMEM; }

int32_t cat_sys_temp_folder(uint8_t **result) {
    const char *folder = getenv("TMPDIR");
    int32_t error = cat_copy(folder && *folder ? folder : "/tmp", result);
    if (error) return error;
    size_t length = strlen((char *)*result);
    while (length > 1 && (*result)[length - 1] == '/') (*result)[--length] = 0;
    return 0;
}

int32_t cat_sys_variable(const uint8_t *name, uint8_t **result) {
    const char *value = getenv((const char *)name);
    return value ? cat_copy(value, result) : ENOENT;
}

#endif

/* The systems treat folders differently here, so this refuses them on every one. */
int32_t cat_sys_move_file(const uint8_t *from, const uint8_t *to) {
    return cat_sys_path_kind(from) == 2 || cat_sys_path_kind(to) == 2 ? EISDIR : cat_rename(from, to);
}

/* --- Processes --- */

/* The end of a pipe that this program keeps must not get into another program that starts at the same time, because the pipe
   would then stay open until that one ends. */
static uint32_t cat_start_state, cat_start_owner;

void cat_sys_exit(int32_t code) { exit(code); }

#ifdef _WIN32

typedef struct {
    uint32_t size;
    wchar_t *reserved, *desktop, *title;
    uint32_t place[7], flags;
    uint16_t show, reserved_size;
    uint8_t *reserved_bytes;
    void *input, *output, *errors;
} cat_startup;
typedef struct {
    void *process, *thread;
    uint32_t process_id, thread_id;
} cat_process;

__declspec(dllimport) unsigned long __stdcall SearchPathW(const wchar_t *, const wchar_t *, const wchar_t *, unsigned long, wchar_t *, wchar_t **);
__declspec(dllimport) int __stdcall CreateProcessW(const wchar_t *, wchar_t *, void *, void *, int, unsigned long, void *, const wchar_t *, cat_startup *, cat_process *);
__declspec(dllimport) int __stdcall CreatePipe(void **, void **, void *, unsigned long);
__declspec(dllimport) int __stdcall SetHandleInformation(void *, unsigned long, unsigned long);
__declspec(dllimport) int __stdcall ReadFile(void *, void *, unsigned long, unsigned long *, void *);
__declspec(dllimport) int __stdcall GetExitCodeProcess(void *, unsigned long *);
__declspec(dllimport) void *__stdcall GetConsoleWindow(void);

/* Windows passes all arguments as one text, and every program splits it again. These are the rules of C programs. */
static void cat_quote(cat_buffer *line, const char *word) {
    cat_append_byte(line, '"');
    while (true) {
        size_t slashes = strspn(word, "\\");
        word += slashes;
        /* Backslashes count twice if a quote follows. */
        for (size_t i = 0; i < (*word == '"' || !*word ? slashes * 2 : slashes); i++) cat_append_byte(line, '\\');
        if (!*word) break;
        if (*word == '"') cat_append_byte(line, '\\');
        cat_append_byte(line, (uint8_t)*word++);
    }
    cat_append_byte(line, '"');
}

/* The full path of a program. A name without a folder is looked up in PATH only, and not in the current folder, where a file
   from somebody else could have the same name. */
static int32_t cat_find_program(const char *name, wchar_t **result) {
    bool has_folder = strpbrk(name, "/\\:") != NULL;
    uint8_t *variable = NULL;
    wchar_t *wide = cat_to_wide(name), *path = NULL, *found = NULL;
    int32_t error = wide ? 0 : ENOMEM;
    if (!error && !*wide) error = ENOENT;
    if (!error && has_folder) {
        path = cat_to_wide(".");
    } else if (!error) {
        error = cat_sys_variable((const uint8_t *)"PATH", &variable);
        if (!error) path = cat_to_wide((char *)variable);
    }
    if (!error && !path) error = ENOMEM;
    /* Windows adds the extension only to a name without a dot, which would miss python3.12.exe. */
    for (int i = 0; i < 2 && !error && !found; i++) {
        size_t length = wcslen(wide);
        wchar_t *full_name = calloc(length + 5, sizeof(wchar_t));
        if (!full_name) {
            error = ENOMEM;
            break;
        }
        wcscpy(full_name, wide);
        if (i == 1) wcscat(full_name, L".exe");
        unsigned long size = SearchPathW(path, full_name, L".exe", 0, NULL, NULL);
        if (size && (found = calloc((size_t)size + 1, sizeof(wchar_t)))) SearchPathW(path, full_name, L".exe", size + 1, found, NULL);
        free(full_name);
    }
    if (!error && !found) error = ENOENT;
    if (!error) {
        /* The command line of a batch file has other rules, so an argument could contain commands. */
        size_t length = wcslen(found);
        while (length && (found[length - 1] == '.' || found[length - 1] == ' ')) length--;
        if (length >= 4 && (!_wcsnicmp(found + length - 4, L".bat", 4) || !_wcsnicmp(found + length - 4, L".cmd", 4))) error = ENOEXEC;
    }
    free(variable);
    free(wide);
    free(path);
    if (error) free(found);
    else *result = found;
    return error;
}

typedef struct {
    void *pipe;
    cat_buffer buffer;
} cat_pipe_reader;

static unsigned long __stdcall cat_read_pipe(void *argument) {
    cat_pipe_reader *reader = argument;
    uint8_t bytes[4096];
    unsigned long count;
    /* After a failure, it still reads, because the other program would wait otherwise. */
    while (ReadFile(reader->pipe, bytes, sizeof bytes, &count, NULL)) cat_append(&reader->buffer, bytes, count);
    return 0;
}

static void cat_close(void *handle) {
    if (handle && handle != CAT_NO_HANDLE) CloseHandle(handle);
}

static int32_t cat_run(const char **words, const char *folder, int32_t *exit_code, cat_buffer *output, cat_buffer *errors) {
    wchar_t *program = NULL, *line = NULL, *wide_folder = NULL;
    int32_t error = cat_find_program(words[0], &program);
    if (error) return error;
    cat_buffer text = {0};
    for (const char **word = words; *word; word++) {
        if (word != words) cat_append_byte(&text, ' ');
        cat_quote(&text, *word);
    }
    cat_append_byte(&text, 0);
    if (!text.has_failed) line = cat_to_wide((char *)text.bytes);
    free(text.bytes);
    if (*folder) wide_folder = cat_to_wide(folder);
    if (!line || (*folder && !wide_folder)) error = ENOMEM;

    cat_startup startup = {.size = sizeof startup};
    cat_process process = {0};
    cat_pipe_reader readers[2] = {{0}};
    if (!error) {
        cat_sys_mutex_lock(&cat_start_state, &cat_start_owner);
        unsigned long flags = 0;
        if (output) {
            startup.flags = 0x100; /* use these handles */
            startup.input = CreateFileW(L"NUL", 0x80000000, 3, NULL, 3, 0, NULL);
            if (startup.input == CAT_NO_HANDLE || !CreatePipe(&readers[0].pipe, &startup.output, NULL, 0)
                || !CreatePipe(&readers[1].pipe, &startup.errors, NULL, 0) || !SetHandleInformation(startup.input, 1, 1)
                || !SetHandleInformation(startup.output, 1, 1) || !SetHandleInformation(startup.errors, 1, 1))
                error = cat_last_error();
            /* A program without a console, such as a game, should not open one for a moment. */
            if (!GetConsoleWindow()) flags = 0x08000000;
        }
        if (!error && !CreateProcessW(program, line, NULL, NULL, 1, flags, NULL, wide_folder, &startup, &process)) error = cat_last_error();
        /* Windows does not tell a missing folder from a file in its place. */
        if (error == ENOTDIR && !cat_sys_path_kind((const uint8_t *)folder)) error = ENOENT;
        cat_close(startup.input);
        cat_close(startup.output);
        cat_close(startup.errors);
        cat_sys_mutex_unlock(&cat_start_state, &cat_start_owner);
    }
    if (!error) {
        if (output) {
            /* Both are read at the same time, because the program would wait if one of them was full. */
            void *thread = CreateThread(NULL, 0, cat_read_pipe, &readers[1], 0, NULL);
            /* Without a thread, the program gets an error when it writes messages, instead of waiting forever. */
            if (!thread) {
                cat_close(readers[1].pipe);
                readers[1].pipe = NULL;
                error = ENOMEM;
            }
            cat_read_pipe(&readers[0]);
            if (thread) {
                WaitForSingleObject(thread, 0xFFFFFFFF);
                CloseHandle(thread);
            }
            *output = readers[0].buffer;
            *errors = readers[1].buffer;
        }
        unsigned long code = 0;
        WaitForSingleObject(process.process, 0xFFFFFFFF);
        if (!GetExitCodeProcess(process.process, &code)) error = cat_last_error();
        *exit_code = (int32_t)code;
        CloseHandle(process.process);
        CloseHandle(process.thread);
    }
    cat_close(readers[0].pipe);
    cat_close(readers[1].pipe);
    free(program);
    free(line);
    free(wide_folder);
    return error;
}

#else

#include <poll.h>
#include <spawn.h>
#include <sys/wait.h>
#ifdef __APPLE__
#include <crt_externs.h>
#define CAT_ENVIRONMENT (*_NSGetEnviron())
#else
extern char **environ;
#define CAT_ENVIRONMENT environ
#endif

static void cat_close(int file) {
    if (file >= 0) close(file);
}

/* A pipe that other programs do not get. Its numbers are above those of the standard input and output, even if these are closed. */
static int32_t cat_make_pipe(int *ends) {
    int low[2];
    if (pipe(low) != 0) return errno;
    int32_t error = 0;
    for (int i = 0; i < 2; i++) {
        ends[i] = fcntl(low[i], F_DUPFD_CLOEXEC, 3);
        if (ends[i] < 0) error = errno;
    }
    close(low[0]);
    close(low[1]);
    return error;
}

static int32_t cat_run(const char **words, const char *folder, int32_t *exit_code, cat_buffer *output, cat_buffer *errors) {
    if (!*words[0]) return ENOENT;
    /* A path means the same program with and without another folder. */
    uint8_t *program = NULL;
    if (strchr(words[0], '/')) {
        int32_t error = cat_sys_full_path((const uint8_t *)words[0], &program);
        if (error) return error;
    }
    posix_spawn_file_actions_t actions;
    int32_t error = posix_spawn_file_actions_init(&actions);
    if (error) {
        free(program);
        return error;
    }
    int out[2] = {-1, -1}, err[2] = {-1, -1};
    pid_t process = 0;
    if (*folder) error = posix_spawn_file_actions_addchdir_np(&actions, folder);

    cat_sys_mutex_lock(&cat_start_state, &cat_start_owner);
    if (output) {
        if (!error) error = cat_make_pipe(out);
        if (!error) error = cat_make_pipe(err);
        if (!error) error = posix_spawn_file_actions_addopen(&actions, 0, "/dev/null", O_RDONLY, 0);
        if (!error) error = posix_spawn_file_actions_adddup2(&actions, out[1], 1);
        if (!error) error = posix_spawn_file_actions_adddup2(&actions, err[1], 2);
    }
    if (!error) error = posix_spawnp(&process, program ? (char *)program : words[0], &actions, NULL, (char *const *)words, CAT_ENVIRONMENT);
    cat_close(out[1]);
    cat_close(err[1]);
    cat_sys_mutex_unlock(&cat_start_state, &cat_start_owner);
    posix_spawn_file_actions_destroy(&actions);
    free(program);

    if (!error) {
        if (output) {
            /* Both are read at the same time, because the program would wait if one of them was full. */
            struct pollfd waiting[2] = {{.fd = out[0], .events = POLLIN}, {.fd = err[0], .events = POLLIN}};
            cat_buffer *buffers[2] = {output, errors};
            while (waiting[0].fd >= 0 || waiting[1].fd >= 0) {
                if (poll(waiting, 2, -1) < 0) {
                    if (errno == EINTR) continue;
                    error = errno;
                    break;
                }
                for (int i = 0; i < 2; i++) {
                    if (waiting[i].fd < 0 || !waiting[i].revents) continue;
                    uint8_t bytes[4096];
                    ssize_t count = read(waiting[i].fd, bytes, sizeof bytes);
                    if (count > 0) cat_append(buffers[i], bytes, (size_t)count);
                    else if (count == 0 || errno != EINTR) waiting[i].fd = -1;
                }
            }
            /* If reading failed, the program gets an error when it writes, instead of waiting forever. */
            cat_close(out[0]);
            cat_close(err[0]);
            out[0] = err[0] = -1;
        }
        int status = 0;
        pid_t done;
        do done = waitpid(process, &status, 0); while (done < 0 && errno == EINTR);
        if (done < 0) error = errno;
        /* Shells use the same number for a program that a signal has ended. */
        *exit_code = WIFSIGNALED(status) ? 128 + WTERMSIG(status) : WEXITSTATUS(status);
    }
    cat_close(out[0]);
    cat_close(err[0]);
    return error;
}

#endif

/* `words` are the program and its arguments, each with a zero byte at its end. Without `output`, the program uses the input and the
   output of this one. */
int32_t cat_sys_run_process(const uint8_t *words, size_t count, const uint8_t *folder, int32_t *exit_code, uint8_t **output,
                            size_t *output_length, uint8_t **errors, size_t *errors_length) {
    const char **list = calloc(count + 1, sizeof(char *));
    if (!list) return ENOMEM;
    for (size_t i = 0; i < count; i++) {
        list[i] = (const char *)words;
        words += strlen(list[i]) + 1;
    }
    /* What was printed before has to be visible before the output of the program. */
    fflush(stdout);
    cat_buffer out = {0}, err = {0};
    int32_t error = cat_run(list, (const char *)folder, exit_code, output ? &out : NULL, output ? &err : NULL);
    free(list);
    if (!error && (out.has_failed || err.has_failed)) error = ENOMEM;
    if (error || !output) {
        free(out.bytes);
        free(err.bytes);
        return error;
    }
    *output = out.bytes;
    *output_length = out.length;
    *errors = err.bytes;
    *errors_length = err.length;
    return 0;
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
