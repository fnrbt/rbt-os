// Shared by host.c, which is Linux code, and the Win64 code in consumer.c and kernel32.c.
#pragma once
#include <stdint.h>

#define WINAPI_ABI __attribute__((ms_abi))

enum { TcpConnect = 1, TcpSend, TcpRecv, TcpPoll, TcpClose }; // RbtTcpCall operations.

enum Control {
    Grant,            // Grant the echo port, or with 0 revoke it.
    EchoPort,
    OtherPort,        // It listens, but is never granted.
    OtherConnections, // How many connections reached it since the last call.
    PausePeer,        // With 1, the peer stops reading.
    ClosePeer,        // The peer closes all its connections.
    Milliseconds,
    SleepFor,
    HandleOpen,       // Whether this handle is open.
    Handles,          // How many are open.
    Waiting,          // Threads now waiting for this event.
    Sections          // Critical sections that exist.
};

enum Section { SectionCreate, SectionEnter, SectionLeave, SectionDelete };

struct Stats {
    int32_t calls, connects, open, denied, wouldBlock;
    int32_t violations; // Calls outside the RbtTcpCall or KERNEL32 contract.
};

typedef void WINAPI_ABI ThreadEntry(void *);

struct Host {
    int64_t (WINAPI_ABI *tcp)(int64_t op, void *buffer, int64_t length, int64_t token);
    int64_t (WINAPI_ABI *control)(int64_t what, int64_t value);
    void (WINAPI_ABI *stats)(struct Stats *);
    // Threads and KERNEL32 objects, on pthreads.
    int64_t (WINAPI_ABI *thread)(ThreadEntry *, void *);
    void (WINAPI_ABI *join)(int64_t thread);
    int64_t (WINAPI_ABI *createEvent)(int32_t manual, int32_t signaled); // 0 if there are too many.
    int32_t (WINAPI_ABI *setEvent)(int64_t);
    int32_t (WINAPI_ABI *closeHandle)(int64_t);
    uint32_t (WINAPI_ABI *wait)(int64_t event, uint32_t ms);
    void (WINAPI_ABI *section)(int32_t what, void **section); // The mutex is kept in *section.
};

typedef int32_t WINAPI_ABI TestEntry(const struct Host *); // 0, or the failing line.
