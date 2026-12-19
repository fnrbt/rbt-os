#define _GNU_SOURCE
#include "contract.h"
#include "../paging/grants.h"

#include <asm/prctl.h>
#include <errno.h>
#include <fcntl.h>
#include <setjmp.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <ucontext.h>
#include <unistd.h>

#define CHECK(x) do { if (!(x)) grant_fail(#x); } while (0)
#define ARENA_SIZE (SlotCount * DemandPage)
#define GRANT_SIZE (FrameReadOnly * DemandPage)
#define WRITE_OFFSET (DemandPage - 17)

struct Root {
    unsigned char *base;
    int fd;
    unsigned maps, drops, flushes, live;
};

void grant_fail(const char *reason)
{
    fprintf(stderr, "demand: %s\n", reason);
    exit(EXIT_FAILURE);
}

__attribute__((ms_abi)) void *HostWin_memset(void *dst, int c, size_t size)
{
    return memset(dst, c, size);
}

void demand_install_pcr(void *pcr)
{
    CHECK(syscall(SYS_arch_prctl, ARCH_SET_GS, pcr) == 0);
}

void *grant_base(struct Root *root) { return root->base; }

int grant_map(struct Root *root, unsigned slot, unsigned long long pfn, unsigned rights)
{
    /* The descriptor grants two data extents only; the resident table PFN
     * is not backed by a descriptor. No execute or write-only grant. */
    if (slot >= SlotCount || pfn < FrameWritable || pfn > FrameReadOnly ||
        (rights != 1 && rights != 3))
        return -1;
    int prot = rights & 2 ? PROT_READ | PROT_WRITE : PROT_READ;
    if (mmap(root->base + slot * DemandPage, DemandPage, prot,
             MAP_SHARED | MAP_FIXED, root->fd, (pfn - 1) * DemandPage) == MAP_FAILED)
        return -1;
    root->live |= 1u << slot;
    ++root->maps;
    return 0;
}

int grant_drop(struct Root *root, unsigned slot, unsigned count)
{
    if (!count || slot >= SlotCount || count > SlotCount - slot)
        return -1;
    if (mmap(root->base + slot * DemandPage, count * DemandPage, PROT_NONE,
             MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0) == MAP_FAILED)
        return -1;
    root->live &= ~(((1u << count) - 1) << slot);
    ++root->drops;
    return 0;
}

void grant_flush(struct Root *root)
{
    /* mmap replaces stale translations synchronously; no privileged flush. */
    atomic_thread_fence(memory_order_seq_cst);
    ++root->flushes;
}

struct Probe {
    volatile unsigned char *address;
    unsigned write;
    sigjmp_buf recover;
};

_Static_assert(ATOMIC_POINTER_LOCK_FREE == 2, "probe publication in the signal handler");
static _Thread_local _Atomic(struct Probe *) active;

static void fault_signal(int signo, siginfo_t *info, void *raw_context)
{
    struct Probe *probe = atomic_load_explicit(&active, memory_order_relaxed);
    const ucontext_t *context = raw_context;
    const greg_t error = context->uc_mcontext.gregs[REG_ERR];
    /* Match the exact faulting byte and a user data access of the right class. */
    if (probe && info->si_code == SEGV_ACCERR && (volatile void *)info->si_addr == probe->address &&
        (error & (2 | 4 | 16)) == (4 | (probe->write ? 2 : 0)))
        siglongjmp(probe->recover, 1);
    _exit(128 + signo);
}

/* The signal handler only captures the Linux fault. Run the NT resolver in
 * ordinary execution context and explicitly reissue the same memory access. */
static __attribute__((noinline)) int access_byte(volatile unsigned char *address,
                                                  unsigned write, volatile unsigned char value)
{
    struct Probe probe = { .address = address, .write = write };
    if (sigsetjmp(probe.recover, 1)) {
        atomic_store_explicit(&active, NULL, memory_order_relaxed);
        return -1;
    }
    atomic_store_explicit(&active, &probe, memory_order_relaxed);
    atomic_signal_fence(memory_order_seq_cst);
    if (!write)
        value = *address;
    else
        *address = value;
    atomic_signal_fence(memory_order_seq_cst);
    atomic_store_explicit(&active, NULL, memory_order_relaxed);
    return value;
}

static void transfer(int socket, int *fd, int send_grant)
{
    char byte = 'd';
    struct iovec data = { .iov_base = &byte, .iov_len = 1 };
    union { struct cmsghdr align; unsigned char bytes[CMSG_SPACE(sizeof(*fd))]; } control;
    struct msghdr message = {
        .msg_iov = &data, .msg_iovlen = 1,
        .msg_control = control.bytes, .msg_controllen = sizeof(control.bytes)
    };
    struct cmsghdr *header;
    if (send_grant) {
        header = CMSG_FIRSTHDR(&message);
        header->cmsg_level = SOL_SOCKET;
        header->cmsg_type = SCM_RIGHTS;
        header->cmsg_len = CMSG_LEN(sizeof(*fd));
        memcpy(CMSG_DATA(header), fd, sizeof(*fd));
        CHECK(sendmsg(socket, &message, MSG_NOSIGNAL) == 1);
    } else {
        CHECK(recvmsg(socket, &message, MSG_CMSG_CLOEXEC) == 1);
        CHECK(byte == 'd' && !(message.msg_flags & (MSG_TRUNC | MSG_CTRUNC)));
        header = CMSG_FIRSTHDR(&message);
        CHECK(header && header->cmsg_level == SOL_SOCKET && header->cmsg_type == SCM_RIGHTS &&
              header->cmsg_len == CMSG_LEN(sizeof(*fd)) && !CMSG_NXTHDR(&message, header));
        memcpy(fd, CMSG_DATA(header), sizeof(*fd));
    }
}

static void run_identity(unsigned char *base, int socket, unsigned char tag)
{
    struct Root root = { .base = base };
    transfer(socket, &root.fd, 0);
    CHECK(close(socket) == 0);
    demand_init(&root);
    CHECK(!root.maps && !root.live);

    unsigned char *rw = base + SlotWritable * DemandPage;
    unsigned char *ro = base + SlotReadOnly * DemandPage;
    unsigned char *exhausted = base + SlotExhausted * DemandPage;
    CHECK(access_byte(ro, 1, tag) == -1);
    CHECK(demand_fault(ro, 1) == DEMAND_DENIED);
    CHECK(access_byte(ro, 1, tag) == -1 && !root.maps && !root.live);

    CHECK(access_byte(rw + WRITE_OFFSET, 1, tag) == -1);
    CHECK(demand_fault(rw + WRITE_OFFSET, 1) == DEMAND_RESOLVED);
    CHECK(access_byte(rw + WRITE_OFFSET, 1, tag) == tag);
    CHECK(access_byte(ro, 0, 0) == -1);
    CHECK(demand_fault(ro, 0) == DEMAND_RESOLVED);
    CHECK(access_byte(ro, 0, 0) == 0);

    CHECK(access_byte(ro + WRITE_OFFSET, 1, tag) == -1);
    CHECK(demand_fault(ro + WRITE_OFFSET, 1) == DEMAND_DENIED);
    CHECK(access_byte(ro + WRITE_OFFSET, 1, tag) == -1);
    CHECK(access_byte(exhausted, 0, 0) == -1);
    CHECK(demand_fault(exhausted, 0) == DEMAND_EXHAUSTED);
    CHECK(access_byte(exhausted, 0, 0) == -1);
    for (unsigned slot = SlotSystem; slot < SlotCount; ++slot)
        CHECK(access_byte(base + slot * DemandPage, 0, 0) == -1);
    CHECK(root.live == ((1u << SlotWritable) | (1u << SlotReadOnly)));
    CHECK(root.maps == 4 && root.drops == 2 && root.flushes == 2);
    CHECK(munmap(base, ARENA_SIZE) == 0 && close(root.fd) == 0);
}

struct Identity {
    pid_t child;
    int channel, fd;
    unsigned char tag;
};

int main(void)
{
    CHECK(sysconf(_SC_PAGESIZE) == DemandPage);
    unsigned char *base = mmap(NULL, ARENA_SIZE, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(base != MAP_FAILED);
    struct sigaction handler = { .sa_sigaction = fault_signal, .sa_flags = SA_SIGINFO };
    CHECK(sigemptyset(&handler.sa_mask) == 0 && sigaction(SIGSEGV, &handler, NULL) == 0);

    struct Identity identities[] = {{ .tag = 0x38 }, { .tag = 0x61 }};
    const unsigned count = sizeof(identities) / sizeof(*identities);
    for (unsigned i = 0; i < count; ++i) {
        struct Identity *identity = &identities[i];
        int sockets[2];
        CHECK(socketpair(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0, sockets) == 0);
        identity->child = fork();
        CHECK(identity->child >= 0);
        if (identity->child == 0) {
            CHECK(close(sockets[0]) == 0);
            for (unsigned previous = 0; previous < i; ++previous)
                CHECK(close(identities[previous].channel) == 0);
            run_identity(base, sockets[1], identity->tag);
            _exit(EXIT_SUCCESS);
        }
        identity->channel = sockets[0];
        CHECK(close(sockets[1]) == 0);
    }

    /* Neither child could inherit any backing descriptor: both are already
     * forked. At equal VAs and equal logical PFNs, give them distinct fds. */
    unsigned char bytes[GRANT_SIZE];
    for (unsigned i = 0; i < count; ++i) {
        struct Identity *identity = &identities[i];
        identity->fd = memfd_create("demand-data", MFD_CLOEXEC | MFD_ALLOW_SEALING);
        CHECK(identity->fd >= 0);
        memset(bytes, 0xaa + i, sizeof(bytes));
        CHECK(pwrite(identity->fd, bytes, sizeof(bytes), 0) == sizeof(bytes));
        CHECK(fcntl(identity->fd, F_ADD_SEALS, F_SEAL_GROW | F_SEAL_SHRINK | F_SEAL_SEAL) == 0);
        transfer(identity->channel, &identity->fd, 1);
        CHECK(close(identity->channel) == 0);
    }
    for (unsigned i = 0; i < count; ++i) {
        int status;
        pid_t got;
        do { got = waitpid(identities[i].child, &status, 0); } while (got < 0 && errno == EINTR);
        CHECK(got == identities[i].child && WIFEXITED(status) && WEXITSTATUS(status) == 0);
    }
    for (unsigned i = 0; i < count; ++i) {
        CHECK(pread(identities[i].fd, bytes, sizeof(bytes), 0) == sizeof(bytes));
        for (unsigned j = 0; j < sizeof(bytes); ++j)
            CHECK(bytes[j] == (j == WRITE_OFFSET ? identities[i].tag : 0));
        CHECK(close(identities[i].fd) == 0);
    }
    CHECK(access_byte(base, 0, 0) == -1 && munmap(base, ARENA_SIZE) == 0);
    puts("demand: real ARM3 resolver zeroed and retried delegated pages in both private roots; read-only and exhaustion denied");
    return EXIT_SUCCESS;
}
