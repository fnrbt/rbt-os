// Usage: host WINHTTP.dll CONSUMER.exe BROKER_SOCKET SCENARIO PORT
// Loads both PE files at their preferred addresses, binds their imports to each other and to the
// KERNEL32 functions below, and runs them natively. The DLL is the shipped one: its SYSCALL is
// trapped with seccomp, and each call goes to the broker in Program.fs.
// For these trusted images only: the checks catch build mistakes and are no sandbox.
// Exit status: 0 passed, 1 a CHECK failed, 2 the test could not run.
#define _GNU_SOURCE
#include <errno.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <pthread.h>
#include <signal.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/syscall.h>
#include <sys/un.h>
#include <time.h>
#include <ucontext.h>
#include <unistd.h>

#if !defined __linux__ || !defined __x86_64__
#error "This test runs Win64 code natively and needs x86-64 Linux."
#endif
#define WINAPI __attribute__((ms_abi))
#define REQUIRE(condition) do { if (!(condition)) fail(#condition); } while (0)
enum { ResourceCall = 0x71000004, MaxMessage = 4096 };

static _Noreturn void fail(const char *what)
{
    fprintf(stderr, "host: failed: %s (%s)\n", what, strerror(errno));
    _exit(2);
}

// --- RbtResourceCall --------------------------------------------------------------

static int broker;
static pthread_mutex_t brokerLock = PTHREAD_MUTEX_INITIALIZER; // The pager serializes calls, too.
static __thread int sectionsHeld;

static void transfer(int out, void *data, size_t size)
{
    for (char *at = data; size;) {
        const ssize_t n = out ? send(broker, at, size, MSG_NOSIGNAL) : recv(broker, at, size, 0);
        if (n < 0 && errno == EINTR) continue;
        REQUIRE(n > 0);
        at += n;
        size -= (size_t)n;
    }
}

static int64_t resourceCall(int64_t service, int64_t op, void *buffer, int64_t length)
{
    REQUIRE(length >= 0 && length <= MaxMessage && !sectionsHeld);
    int64_t head[3] = {service, op, length}, result;
    pthread_mutex_lock(&brokerLock);
    transfer(1, head, sizeof head);
    transfer(1, buffer, (size_t)length);
    transfer(0, &result, sizeof result);
    REQUIRE(result <= length);
    if (result > 0) transfer(0, buffer, (size_t)result);
    pthread_mutex_unlock(&brokerLock);
    return result;
}

// Synchronous, at the DLL's own SYSCALL, so this may use any function.
static void onTrap(int signal, siginfo_t *info, void *context)
{
    (void)signal;
    greg_t *regs = ((ucontext_t *)context)->uc_mcontext.gregs;
    if (info->si_syscall != ResourceCall) _exit(2);
    const int saved = errno;
    regs[REG_RAX] = resourceCall(regs[REG_R10], regs[REG_RDX], (void *)regs[REG_R8], regs[REG_R9]);
    regs[REG_RCX] = regs[REG_R11] = 0x5a5a5a5a5a5a5a5a; // SYSCALL destroys these.
    errno = saved;
}

static void trapSyscall(void)
{
    struct sigaction action = {.sa_sigaction = onTrap, .sa_flags = SA_SIGINFO | SA_NODEFER};
    REQUIRE(sigaction(SIGSYS, &action, NULL) == 0);
    struct sock_filter code[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, ResourceCall, 0, 1),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_TRAP),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW)
    };
    struct sock_fprog program = {.len = sizeof code / sizeof *code, .filter = code};
    REQUIRE(prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) == 0);
    REQUIRE(prctl(PR_SET_SECCOMP, SECCOMP_MODE_FILTER, &program) == 0);
}

// --- KERNEL32 -----------------------------------------------------------------------

static __thread uint32_t lastError;
static uint16_t commandLine[128];
static int sections;

static uint32_t WINAPI GetLastError(void) { return lastError; }
static void WINAPI SetLastError(uint32_t error) { lastError = error; }
static const uint16_t *WINAPI GetCommandLineW(void) { return commandLine; }
static int32_t WINAPI DisableThreadLibraryCalls(void *module) { return module != NULL; }

static uint32_t WINAPI GetTickCount(void)
{
    struct timespec now;
    REQUIRE(clock_gettime(CLOCK_MONOTONIC, &now) == 0);
    return (uint32_t)(now.tv_sec * 1000 + now.tv_nsec / 1000000 - 5000); // So that it can wrap.
}

static void WINAPI Sleep(uint32_t ms)
{
    REQUIRE(!sectionsHeld);
    usleep(ms * 1000);
}

static void WINAPI InitializeCriticalSection(void **section)
{
    pthread_mutex_t *mutex = malloc(sizeof *mutex);
    REQUIRE(mutex && !*section && pthread_mutex_init(mutex, NULL) == 0);
    *section = mutex;
    ++sections;
}

static void WINAPI EnterCriticalSection(void **section)
{
    REQUIRE(*section && !sectionsHeld);
    pthread_mutex_lock(*section);
    ++sectionsHeld;
}

static void WINAPI LeaveCriticalSection(void **section)
{
    REQUIRE(sectionsHeld == 1);
    --sectionsHeld;
    pthread_mutex_unlock(*section);
}

static void WINAPI DeleteCriticalSection(void **section)
{
    REQUIRE(*section && pthread_mutex_destroy(*section) == 0);
    free(*section);
    *section = NULL;
    --sections;
}

struct Thread {
    pthread_t thread;
    uint32_t (WINAPI *entry)(void *);
    void *argument;
};

static void *runThread(void *thread)
{
    const struct Thread *self = thread;
    self->entry(self->argument);
    return NULL;
}

static void *WINAPI CreateThread(void *security, uint64_t stack, uint32_t (WINAPI *entry)(void *), void *argument,
                                 uint32_t flags, uint32_t *id)
{
    REQUIRE(!security && !stack && !flags && !id);
    struct Thread *thread = malloc(sizeof *thread);
    REQUIRE(thread);
    *thread = (struct Thread){.entry = entry, .argument = argument};
    REQUIRE(pthread_create(&thread->thread, NULL, runThread, thread) == 0);
    return thread;
}

static uint32_t WINAPI WaitForSingleObject(void *thread, uint32_t ms)
{
    REQUIRE(ms == UINT32_MAX && pthread_join(((struct Thread *)thread)->thread, NULL) == 0);
    return 0;
}

static int32_t WINAPI CloseHandle(void *thread) { free(thread); return 1; }

#define FUNCTION(name) {#name, (void *)name}
static const struct { const char *name; void *address; } kernel32[] = {
    FUNCTION(GetLastError), FUNCTION(SetLastError), FUNCTION(GetCommandLineW), FUNCTION(DisableThreadLibraryCalls),
    FUNCTION(GetTickCount), FUNCTION(Sleep), FUNCTION(InitializeCriticalSection), FUNCTION(EnterCriticalSection),
    FUNCTION(LeaveCriticalSection), FUNCTION(DeleteCriticalSection), FUNCTION(CreateThread),
    FUNCTION(WaitForSingleObject), FUNCTION(CloseHandle)
};

// --- the images -----------------------------------------------------------------------

static uint16_t read16(const uint8_t *at) { uint16_t value; memcpy(&value, at, sizeof value); return value; }
static uint32_t read32(const uint8_t *at) { uint32_t value; memcpy(&value, at, sizeof value); return value; }
static uint64_t read64(const uint8_t *at) { uint64_t value; memcpy(&value, at, sizeof value); return value; }

static uint8_t *map(const char *path)
{
    FILE *stream = fopen(path, "rb");
    REQUIRE(stream);
    static uint8_t file[1 << 20];
    const size_t size = fread(file, 1, sizeof file, stream);
    fclose(stream);
    REQUIRE(size > 1024 && size < sizeof file && read16(file) == 0x5a4d);
    const uint32_t pe = read32(file + 60);
    REQUIRE(pe < size - 512 && read32(file + pe) == 0x4550 && read16(file + pe + 4) == 0x8664);
    const uint8_t *optional = file + pe + 24, *section = optional + read16(file + pe + 20);
    REQUIRE(read16(optional) == 0x20b);
    const uint32_t imageSize = read32(optional + 56), headers = read32(optional + 60);
    uint8_t *image = mmap((void *)read64(optional + 24), imageSize, PROT_READ | PROT_WRITE,
                          MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    REQUIRE(image == (uint8_t *)read64(optional + 24));
    memcpy(image, file, headers);
    for (uint32_t i = read16(file + pe + 6); i--; section += 40) {
        const uint32_t virtualSize = read32(section + 8), rawSize = read32(section + 16), raw = read32(section + 20);
        REQUIRE(read32(section + 12) + (uint64_t)virtualSize <= imageSize && raw + (uint64_t)rawSize <= size);
        memcpy(image + read32(section + 12), file + raw, rawSize < virtualSize ? rawSize : virtualSize);
    }
    return image;
}

static const uint8_t *optionalOf(const uint8_t *image) { return image + read32(image + 60) + 24; }

static void *exportOf(const uint8_t *image, const char *name)
{
    const uint8_t *table = image + read32(optionalOf(image) + 112);
    for (uint32_t i = 0; i < read32(table + 24); ++i) {
        if (strcmp((const char *)image + read32(image + read32(table + 32) + 4 * i), name)) continue;
        const uint16_t ordinal = read16(image + read32(table + 36) + 2 * i);
        return (void *)(image + read32(image + read32(table + 28) + 4 * ordinal));
    }
    return NULL;
}

static void *find(const char *dll, const char *name, const uint8_t *winhttp)
{
    if (!strcasecmp(dll, "winhttp.dll") && winhttp) return exportOf(winhttp, name);
    if (strcasecmp(dll, "kernel32.dll")) return NULL;
    for (size_t i = 0; i < sizeof kernel32 / sizeof *kernel32; ++i)
        if (!strcmp(kernel32[i].name, name)) return kernel32[i].address;
    return NULL;
}

static void *bindImage(uint8_t *image, const uint8_t *winhttp)
{
    for (const uint8_t *entry = image + read32(optionalOf(image) + 120); read32(entry + 12); entry += 20) {
        const char *dll = (const char *)image + read32(entry + 12);
        for (uint8_t *slot = image + read32(entry + 16); read64(slot); slot += 8) {
            const char *name = (const char *)image + read64(slot) + 2;
            void *address = find(dll, name, winhttp);
            if (!address) {
                fprintf(stderr, "host: no %s in %s\n", name, dll);
                exit(2);
            }
            memcpy(slot, &address, sizeof address);
        }
    }
    const uint8_t *section = optionalOf(image) + read16(image + read32(image + 60) + 20);
    for (uint32_t i = read16(image + read32(image + 60) + 6); i--; section += 40) {
        const uint32_t flags = read32(section + 36);
        const int protection = PROT_READ | (flags >> 31 ? PROT_WRITE : 0) | (flags & 0x20000000 ? PROT_EXEC : 0);
        REQUIRE(mprotect(image + read32(section + 12), read32(section + 8), protection) == 0);
    }
    return image + read32(optionalOf(image) + 16);
}

int main(int argc, char **argv)
{
    REQUIRE(argc == 6);
    alarm(60);
    uint8_t *const dll = map(argv[1]), *const exe = map(argv[2]);
    int32_t (WINAPI *const dllMain)(void *, uint32_t, void *) = bindImage(dll, NULL);
    int32_t (WINAPI *const entry)(void) = bindImage(exe, dll);

    struct sockaddr_un address = {.sun_family = AF_UNIX};
    REQUIRE(strlen(argv[3]) < sizeof address.sun_path);
    strcpy(address.sun_path, argv[3]);
    broker = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    REQUIRE(broker >= 0 && connect(broker, (struct sockaddr *)&address, sizeof address) == 0);
    char text[sizeof commandLine / 2];
    const int length = snprintf(text, sizeof text, "%s %s", argv[4], argv[5]);
    REQUIRE(length > 0 && (size_t)length < sizeof text);
    for (int i = 0; i < length; ++i) commandLine[i] = (uint8_t)text[i];
    trapSyscall();

    REQUIRE(dllMain(dll, 1, NULL) && sections == 1);
    const int32_t line = entry();
    if (line) {
        fprintf(stderr, "consumer.c:%d: CHECK failed, last error %u\n", line, lastError);
        return 1;
    }
    REQUIRE(dllMain(dll, 0, NULL) && sections == 0);
    return 0;
}
