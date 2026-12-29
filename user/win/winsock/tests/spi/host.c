// Usage: host CONSUMER.exe
// Maps the import-free, fixed-base image that check.sh links and calls its TestMain
// natively. Only two things are not the provider's own code: KERNEL32 (kernel32.c, on
// pthreads here) and the transport behind RbtTcpCall (here), which uses real TCP sockets to echo peers on
// ephemeral ports of 127.0.0.1. It enforces a one-endpoint grant as the broker would;
// the broker itself is not tested here.
// For that trusted image only: the checks catch build mistakes and are no sandbox.
// Exit status: 0 passed, 1 a CHECK failed, 2 the test could not run.
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <poll.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>
#include "host.h"

#if !defined __linux__ || !defined __x86_64__
#error "This test runs Win64 code natively and needs x86-64 Linux."
#endif

#define REQUIRE(condition) do { if (!(condition)) fail(#condition); } while (0)

enum {
    PageSize = 4096, MaxFile = 64 << 20, MaxImage = 256 << 20,
    SectionExecute = 0x20000000, SectionRead = 0x40000000,
    MaxSockets = 256, MaxPeers = 32,
    // As in TcpGrant.fs, whose results this transport follows.
    MaxTransfer = 1460, MaxStreams = 5, TokenBase = 0x12345600,
    PollRead = 1, PollWrite = 4, PollHangup = 16, PollInvalid = 32,
    WsaAccess = 10013, WsaInvalid = 10022, WsaTooMany = 10024, WsaWouldBlock = 10035,
    WsaNotSocket = 10038, WsaUnsupported = 10045, WsaReset = 10054, WsaRefused = 10061
};
#define SECTION_WRITE 0x80000000u
#define IMAGE_BASE 0x8000000000ull

static _Noreturn void fail(const char *what)
{
    fprintf(stderr, "host: failed: %s\n", what);
    exit(2);
}

// --- the echo peer ---------------------------------------------------------------

static int echoListener, otherListener; // Only the first is ever granted.
static uint16_t echoPort, otherPort;
static atomic_bool peerPaused, peerClose;

static int listenLoopback(uint16_t *port)
{
    struct sockaddr_in address = {.sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK)};
    socklen_t length = sizeof address;
    const int fd = socket(AF_INET, SOCK_STREAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0);
    REQUIRE(fd >= 0);
    REQUIRE(bind(fd, (struct sockaddr *)&address, sizeof address) == 0 && listen(fd, 16) == 0);
    REQUIRE(getsockname(fd, (struct sockaddr *)&address, &length) == 0);
    *port = ntohs(address.sin_port);
    return fd;
}

// Echo every connection. While paused, read nothing; on peerClose, close them all.
static void *echo(void *unused)
{
    (void)unused;
    int peers[MaxPeers], count = 0;
    for (;;) {
        if (atomic_load(&peerClose)) {
            while (count) close(peers[--count]);
            atomic_store(&peerClose, false);
        }
        struct pollfd polled[MaxPeers + 1] = {{.fd = echoListener, .events = POLLIN}};
        const int watched = atomic_load(&peerPaused) ? 0 : count;
        for (int i = 0; i < watched; ++i) polled[i + 1] = (struct pollfd){.fd = peers[i], .events = POLLIN};
        REQUIRE(poll(polled, (nfds_t)watched + 1, 5) >= 0);
        for (int i = watched - 1; i >= 0; --i) {
            if (!polled[i + 1].revents) continue;
            char data[4096];
            const ssize_t got = recv(peers[i], data, sizeof data, 0);
            ssize_t put = 0;
            while (got > 0 && put < got) { // The peer's socket blocks.
                const ssize_t n = send(peers[i], data + put, (size_t)(got - put), MSG_NOSIGNAL);
                if (n <= 0) break;
                put += n;
            }
            if (got <= 0 || put < got) {
                close(peers[i]);
                peers[i] = peers[--count];
            }
        }
        if (polled[0].revents) {
            const int fd = accept4(echoListener, NULL, NULL, SOCK_CLOEXEC);
            if (fd >= 0) {
                REQUIRE(count < MaxPeers);
                peers[count++] = fd;
            }
        }
    }
}

// --- the transport ---------------------------------------------------------------

enum { Closed = -1, Revoked = -2 };
static int sockets[MaxSockets]; // Descriptor, Closed or Revoked, by token - TokenBase. Tokens are never reused.
static int socketCount;
static uint16_t granted; // Port on 127.0.0.1, or 0.
static struct Stats stats;
static pthread_mutex_t hostLock = PTHREAD_MUTEX_INITIALIZER; // For everything here and the events.
static _Thread_local int sectionsHeld;

static int64_t violation(const char *what, int64_t error)
{
    fprintf(stderr, "host: transport contract violated: %s\n", what);
    ++stats.violations;
    return -error;
}

static int64_t socketError(void)
{
    switch (errno) {
    case EAGAIN: ++stats.wouldBlock; return -WsaWouldBlock;
    case ECONNREFUSED: return -WsaRefused;
    case ECONNRESET: case EPIPE: return -WsaReset;
    default: perror("host: socket"); return -WsaInvalid;
    }
}

static int64_t connectCall(const uint8_t *address, int64_t length, int64_t token)
{
    if (token) return violation("connect with a token", WsaInvalid);
    if (length != 6) return violation("connect length", WsaInvalid);
    const uint16_t port = (uint16_t)(address[4] << 8 | address[5]);
    const uint8_t loopback[4] = {127, 0, 0, 1};
    if (!granted || memcmp(address, loopback, 4) || port != granted) {
        ++stats.denied;
        return -WsaAccess;
    }
    if (stats.open == MaxStreams) return -WsaTooMany;
    REQUIRE(socketCount < MaxSockets);
    const int fd = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
    REQUIRE(fd >= 0);
    const int small = 8192; // So that a paused peer soon blocks the sender.
    REQUIRE(setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &small, sizeof small) == 0);
    struct sockaddr_in peer = {.sin_family = AF_INET, .sin_port = htons(port), .sin_addr.s_addr = htonl(INADDR_LOOPBACK)};
    if (connect(fd, (struct sockaddr *)&peer, sizeof peer)) {
        const int64_t error = socketError();
        close(fd);
        return error;
    }
    REQUIRE(fcntl(fd, F_SETFL, O_NONBLOCK) == 0);
    sockets[socketCount] = fd;
    ++stats.connects;
    ++stats.open;
    return TokenBase + socketCount++;
}

static void revokeGrant(void)
{
    granted = 0;
    for (int i = 0; i < socketCount; ++i) {
        if (sockets[i] < 0) continue;
        REQUIRE(close(sockets[i]) == 0);
        sockets[i] = Revoked;
        --stats.open;
    }
}

static int64_t tcpCall(int64_t op, void *buffer, int64_t length, int64_t token)
{
    ++stats.calls;
    if (op == TcpConnect) return buffer ? connectCall(buffer, length, token) : violation("null address", WsaInvalid);
    if (op < TcpConnect || op > TcpClose) return violation("operation", WsaUnsupported);
    if (token <= 0) return violation("no token", WsaInvalid);
    if (op == TcpPoll || op == TcpClose) {
        if (length) return violation("poll or close length", WsaInvalid);
    } else if (length < 1 || length > MaxTransfer || !buffer) {
        return violation("transfer size", WsaInvalid);
    }
    const int64_t index = token - TokenBase;
    if (index < 0 || index >= socketCount) return violation("unknown token", WsaNotSocket);
    const int fd = sockets[index];
    if (fd == Closed) return violation("closed token", WsaNotSocket);
    if (fd == Revoked) {
        ++stats.denied;
        return op == TcpPoll ? PollInvalid : -WsaNotSocket;
    }

    if (op == TcpClose) {
        sockets[index] = Closed;
        --stats.open;
        REQUIRE(close(fd) == 0);
        return 0;
    }
    if (op == TcpPoll) {
        struct pollfd polled = {.fd = fd, .events = POLLIN | POLLOUT};
        REQUIRE(poll(&polled, 1, 0) >= 0 && !(polled.revents & POLLNVAL));
        if (polled.revents & (POLLHUP | POLLERR)) return PollRead | PollHangup;
        return ((polled.revents & POLLIN) ? PollRead : 0) | ((polled.revents & POLLOUT) ? PollWrite : 0);
    }
    const ssize_t n = op == TcpSend ? send(fd, buffer, (size_t)length, MSG_NOSIGNAL)
                                    : recv(fd, buffer, (size_t)length, 0);
    return n < 0 ? socketError() : n;
}

// The process's calls are serialized, as TcpGrant.fs requires. None of them blocks for long.
static int64_t WINAPI_ABI hostTcp(int64_t op, void *buffer, int64_t length, int64_t token)
{
    pthread_mutex_lock(&hostLock);
    if (sectionsHeld) violation("transport call inside a critical section", 0);
    const int64_t result = tcpCall(op, buffer, length, token);
    pthread_mutex_unlock(&hostLock);
    return result;
}

// --- KERNEL32 objects ----------------------------------------------------------------

enum { HandleBase = 0x1000, MaxEvents = 1024, WaitObject = 0, WaitTimeout = 0x102, WaitFailed = -1 };
struct Event {
    pthread_cond_t changed;
    bool open, manual, signaled;
    int waiters;
};
static struct Event events[MaxEvents]; // Handles are never reused, so a stale one stays stale.
static int eventCount, sectionCount;

// hostLock held. NULL unless the handle is open.
static struct Event *eventOf(int64_t handle)
{
    const int64_t offset = handle - HandleBase;
    if (offset < 0 || offset % 4 || offset / 4 >= eventCount || !events[offset / 4].open) return NULL;
    return &events[offset / 4];
}

static int64_t WINAPI_ABI hostCreateEvent(int32_t manual, int32_t signaled)
{
    int64_t handle = 0;
    pthread_mutex_lock(&hostLock);
    if (eventCount < MaxEvents) {
        struct Event *event = &events[eventCount];
        pthread_condattr_t attributes;
        REQUIRE(pthread_condattr_init(&attributes) == 0);
        REQUIRE(pthread_condattr_setclock(&attributes, CLOCK_MONOTONIC) == 0);
        REQUIRE(pthread_cond_init(&event->changed, &attributes) == 0);
        pthread_condattr_destroy(&attributes);
        event->open = true;
        event->manual = manual != 0;
        event->signaled = signaled != 0;
        handle = HandleBase + 4 * eventCount++;
    }
    pthread_mutex_unlock(&hostLock);
    return handle;
}

static int32_t WINAPI_ABI hostSetEvent(int64_t handle)
{
    pthread_mutex_lock(&hostLock);
    struct Event *event = eventOf(handle);
    if (event) {
        event->signaled = true;
        pthread_cond_broadcast(&event->changed);
    } else {
        violation("SetEvent on a bad handle", 0);
    }
    pthread_mutex_unlock(&hostLock);
    return event != NULL;
}

static int32_t WINAPI_ABI hostCloseHandle(int64_t handle)
{
    pthread_mutex_lock(&hostLock);
    struct Event *event = eventOf(handle);
    if (!event) violation("CloseHandle on a bad handle", 0);
    else {
        if (event->waiters) violation("CloseHandle on an event with waiters", 0);
        event->open = false;
    }
    pthread_mutex_unlock(&hostLock);
    return event != NULL;
}

static uint32_t WINAPI_ABI hostWait(int64_t handle, uint32_t ms)
{
    struct timespec until;
    REQUIRE(clock_gettime(CLOCK_MONOTONIC, &until) == 0);
    until.tv_sec += ms / 1000;
    until.tv_nsec += ms % 1000 * 1000000l;
    if (until.tv_nsec >= 1000000000) {
        ++until.tv_sec;
        until.tv_nsec -= 1000000000;
    }
    uint32_t result = WaitObject;
    pthread_mutex_lock(&hostLock);
    if (sectionsHeld) violation("wait inside a critical section", 0);
    struct Event *event = eventOf(handle);
    if (!event) {
        violation("WaitForSingleObject on a bad handle", 0);
        result = (uint32_t)WaitFailed;
    } else {
        ++event->waiters;
        while (!event->signaled && result == WaitObject) {
            const int error = ms == UINT32_MAX ? pthread_cond_wait(&event->changed, &hostLock)
                                               : pthread_cond_timedwait(&event->changed, &hostLock, &until);
            REQUIRE(error == 0 || error == ETIMEDOUT);
            if (error && !event->signaled) result = WaitTimeout;
        }
        if (result == WaitObject && !event->manual) event->signaled = false;
        --event->waiters;
    }
    pthread_mutex_unlock(&hostLock);
    return result;
}

// Misuse of a critical section is undefined on Windows, so the test cannot go on.
static _Noreturn void badSection(const char *what)
{
    fprintf(stderr, "host: critical section: %s\n", what);
    exit(1);
}

static void WINAPI_ABI hostSection(int32_t what, void **section)
{
    if (what == SectionCreate) {
        pthread_mutexattr_t attributes;
        pthread_mutex_t *mutex = malloc(sizeof *mutex);
        REQUIRE(mutex && pthread_mutexattr_init(&attributes) == 0);
        REQUIRE(pthread_mutexattr_settype(&attributes, PTHREAD_MUTEX_RECURSIVE) == 0);
        REQUIRE(pthread_mutex_init(mutex, &attributes) == 0);
        pthread_mutexattr_destroy(&attributes);
        if (*section) badSection("initialized twice");
        *section = mutex;
        pthread_mutex_lock(&hostLock);
        ++sectionCount;
        pthread_mutex_unlock(&hostLock);
        return;
    }
    pthread_mutex_t *mutex = *section;
    if (!mutex) badSection("used before its initialization or after its deletion");
    if (what == SectionEnter) {
        REQUIRE(pthread_mutex_lock(mutex) == 0);
        ++sectionsHeld;
    } else if (what == SectionLeave) {
        if (pthread_mutex_unlock(mutex)) badSection("left by a thread that is not its owner");
        --sectionsHeld;
    } else {
        if (pthread_mutex_destroy(mutex)) badSection("deleted while owned");
        free(mutex);
        *section = NULL;
        pthread_mutex_lock(&hostLock);
        --sectionCount;
        pthread_mutex_unlock(&hostLock);
    }
}

struct Thread {
    pthread_t thread;
    ThreadEntry *entry;
    void *argument;
};

static void *runThread(void *thread)
{
    const struct Thread *self = thread;
    self->entry(self->argument);
    return NULL;
}

static int64_t WINAPI_ABI hostThread(ThreadEntry *entry, void *argument)
{
    struct Thread *thread = malloc(sizeof *thread);
    REQUIRE(thread);
    thread->entry = entry;
    thread->argument = argument;
    REQUIRE(pthread_create(&thread->thread, NULL, runThread, thread) == 0);
    return (int64_t)(intptr_t)thread;
}

static void WINAPI_ABI hostJoin(int64_t handle)
{
    struct Thread *thread = (struct Thread *)(intptr_t)handle;
    REQUIRE(pthread_join(thread->thread, NULL) == 0);
    free(thread);
}

// --- controls for the consumer -----------------------------------------------------

static int64_t milliseconds(void)
{
    struct timespec now;
    REQUIRE(clock_gettime(CLOCK_MONOTONIC, &now) == 0);
    return (int64_t)now.tv_sec * 1000 + now.tv_nsec / 1000000;
}

static int64_t WINAPI_ABI hostControl(int64_t what, int64_t value)
{
    switch (what) {
    case Grant:
        pthread_mutex_lock(&hostLock);
        if (value) granted = echoPort;
        else revokeGrant();
        pthread_mutex_unlock(&hostLock);
        return 0;
    case EchoPort: return echoPort;
    case OtherPort: return otherPort;
    case OtherConnections: { // Real connections that reached the port that is never granted.
        int count = 0;
        for (int fd; (fd = accept4(otherListener, NULL, NULL, SOCK_CLOEXEC)) >= 0; ++count) close(fd);
        REQUIRE(errno == EAGAIN);
        return count;
    }
    case PausePeer: atomic_store(&peerPaused, value != 0); return 0;
    case ClosePeer:
        atomic_store(&peerClose, true);
        while (atomic_load(&peerClose)) usleep(1000);
        return 0;
    case Milliseconds: return milliseconds();
    case SleepFor: usleep((useconds_t)(value > 0 ? value * 1000 : 100)); return 0;
    case HandleOpen: case Handles: case Waiting: case Sections: {
        int64_t result = 0;
        pthread_mutex_lock(&hostLock);
        const struct Event *event = eventOf(value);
        if (what == HandleOpen) result = event != NULL;
        else if (what == Waiting) result = event ? event->waiters : 0;
        else if (what == Sections) result = sectionCount;
        else for (int i = 0; i < eventCount; ++i) result += events[i].open;
        pthread_mutex_unlock(&hostLock);
        return result;
    }
    }
    fail("control");
}

static void WINAPI_ABI hostStats(struct Stats *out)
{
    pthread_mutex_lock(&hostLock);
    *out = stats;
    pthread_mutex_unlock(&hostLock);
}

// --- the image ---------------------------------------------------------------------

static uint16_t read16(const uint8_t *at) { uint16_t value; memcpy(&value, at, sizeof value); return value; }
static uint32_t read32(const uint8_t *at) { uint32_t value; memcpy(&value, at, sizeof value); return value; }
static uint64_t read64(const uint8_t *at) { uint64_t value; memcpy(&value, at, sizeof value); return value; }
static uint64_t pages(uint64_t size) { return (size + PageSize - 1) & ~(uint64_t)(PageSize - 1); }

static uint8_t *readFile(const char *path, uint64_t *size)
{
    FILE *file = fopen(path, "rb");
    if (!file) {
        perror(path);
        exit(2);
    }
    REQUIRE(fseek(file, 0, SEEK_END) == 0);
    const long length = ftell(file);
    REQUIRE(length > 0 && length <= MaxFile);
    rewind(file);
    uint8_t *data = malloc((size_t)length);
    REQUIRE(data);
    REQUIRE(fread(data, 1, (size_t)length, file) == (size_t)length);
    fclose(file);
    *size = (uint64_t)length;
    return data;
}

static TestEntry *load(const char *path)
{
    uint64_t size;
    uint8_t *file = readFile(path, &size);
    REQUIRE(sysconf(_SC_PAGESIZE) == PageSize);
    REQUIRE(size >= 64 && read16(file) == 0x5a4d);
    const uint64_t pe = read32(file + 60);
    REQUIRE(pe + 24 <= size && read32(file + pe) == 0x4550);
    REQUIRE(read16(file + pe + 4) == 0x8664);
    const uint32_t count = read16(file + pe + 6), optionalSize = read16(file + pe + 20);
    const uint64_t optional = pe + 24, table = optional + optionalSize;
    REQUIRE(count > 0 && count <= 96 && optionalSize >= 112 + 2 * 8);
    REQUIRE(table + count * 40ull <= size);

    const uint8_t *header = file + optional;
    REQUIRE(read16(header) == 0x20b);
    const uint32_t entry = read32(header + 16), imageSize = read32(header + 56), headers = read32(header + 60);
    REQUIRE(read64(header + 24) == IMAGE_BASE);
    REQUIRE(read32(header + 32) == PageSize);
    REQUIRE(imageSize <= MaxImage && imageSize % PageSize == 0);
    REQUIRE(headers > 0 && headers <= size && headers <= imageSize);
    REQUIRE(read32(header + 108) >= 2);
    REQUIRE(read32(header + 112 + 8) == 0 && read32(header + 112 + 12) == 0); // No imports.

    uint8_t *image = mmap((void *)IMAGE_BASE, imageSize, PROT_READ | PROT_WRITE,
                          MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    if (image == MAP_FAILED) {
        perror("host: mmap");
        exit(2);
    }
    REQUIRE(image == (uint8_t *)IMAGE_BASE); // Old kernels take the address as a hint.
    memcpy(image, file, headers);
    REQUIRE(mprotect(image, pages(headers), PROT_READ) == 0);

    uint64_t next = pages(headers);
    int entryFound = 0;
    for (uint32_t i = 0; i < count; ++i) {
        const uint8_t *section = file + table + i * 40ull;
        const uint32_t virtualSize = read32(section + 8), address = read32(section + 12);
        const uint32_t rawSize = read32(section + 16), raw = read32(section + 20), flags = read32(section + 36);
        REQUIRE(virtualSize > 0 && address == next);
        REQUIRE((uint64_t)address + virtualSize <= imageSize);
        REQUIRE((uint64_t)raw + rawSize <= size);
        REQUIRE(!((flags & SECTION_WRITE) && (flags & SectionExecute)));
        next = address + pages(virtualSize);
        memcpy(image + address, file + raw, rawSize < virtualSize ? rawSize : virtualSize);
        const int protection = (flags & SectionRead ? PROT_READ : 0) | (flags & SECTION_WRITE ? PROT_WRITE : 0) |
                               (flags & SectionExecute ? PROT_EXEC : 0);
        REQUIRE(mprotect(image + address, pages(virtualSize), protection) == 0);
        if ((flags & SectionExecute) && entry >= address && entry - address < virtualSize) entryFound = 1;
    }
    REQUIRE(next == imageSize);
    REQUIRE(entryFound);
    free(file);
    return (TestEntry *)(uintptr_t)(image + entry);
}

int main(int argc, char **argv)
{
    if (argc != 2) {
        fputs("usage: host CONSUMER.exe\n", stderr);
        return 2;
    }
    TestEntry *const testMain = load(argv[1]);
    echoListener = listenLoopback(&echoPort);
    otherListener = listenLoopback(&otherPort);
    pthread_t thread;
    REQUIRE(pthread_create(&thread, NULL, echo, NULL) == 0);

    const struct Host host = {hostTcp, hostControl, hostStats, hostThread, hostJoin, hostCreateEvent,
                              hostSetEvent, hostCloseHandle, hostWait, hostSection};
    const int32_t line = testMain(&host);
    if (line) {
        fprintf(stderr, "consumer.c:%d: CHECK failed\n", line);
        return 1;
    }
    if (stats.violations || stats.open) {
        fprintf(stderr, "host: %d contract violations, %d connections left open\n", stats.violations, stats.open);
        return 1;
    }
    printf("winsock SPI: passed (%d connections, %d transport calls, %d would-block, %d denied)\n",
           stats.connects, stats.calls, stats.wouldBlock, stats.denied);
    return 0;
}
