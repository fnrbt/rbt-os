#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <linux/falloc.h>
#include <setjmp.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <sys/socket.h>
#include <sys/wait.h>
#include <unistd.h>

#if !defined(__linux__) || !defined(__x86_64__)
#error This experiment targets Linux x86-64
#endif

enum slot { PRIVATE, EXECUTIVE, CODE, SLOT_COUNT };
enum identity { A_DIRECT, A_PEER, A_CLIENT, B_DIRECT, ROOT_COUNT };
enum operation { CHECK_PRIVATE, REMAP_PRIVATE, WRITE_EXECUTIVE, CHECK_EXECUTIVE, CRASH, STOP };
struct command { unsigned char operation, value; };
struct root { unsigned char *base; size_t page; };
struct grant { int fd, rights; size_t length; };

static void check(bool ok, const char *what)
{
    if (!ok) {
        fprintf(stderr, "pid %ld: %s (errno %d)\n", (long)getpid(), what, errno);
        exit(EXIT_FAILURE);
    }
}

static unsigned char *address(struct root root, enum slot slot)
{
    return root.base + slot * root.page;
}

/* Only the reserved arena can be replaced. The descriptor grants at most one
 * backing extent; the permissions check also applies to anonymous grants. */
static int map_grant(struct root root, size_t at, struct grant grant,
                     size_t from, size_t size, int rights)
{
    size_t arena = SLOT_COUNT * root.page;
    if (!size || at % root.page || from % root.page || size % root.page ||
        at > arena || size > arena - at || from > grant.length ||
        size > grant.length - from)
        return EINVAL;
    if (rights & ~grant.rights)
        return EACCES;
    int flags = grant.fd < 0 ? MAP_PRIVATE | MAP_ANONYMOUS : MAP_SHARED;
    return mmap(root.base + at, size, rights, flags | MAP_FIXED, grant.fd,
                (off_t)from) == MAP_FAILED ? errno : 0;
}

/* This is signal recovery state, not mapping authority. No faults outside
 * the single volatile access in probe() are recoverable. */
static _Thread_local sigjmp_buf probe_return;
static _Thread_local volatile sig_atomic_t probing;

static void access_fault(int signo)
{
    if (!probing)
        _exit(128 + signo);
    siglongjmp(probe_return, signo);
}

static int probe(volatile unsigned char *byte, bool write_byte)
{
    int signo = sigsetjmp(probe_return, 1);
    if (!signo) {
        probing = 1;
        if (write_byte)
            *byte = 0;
        else
            (void)*byte;
    }
    probing = 0;
    return signo;
}

static bool resident(void *base, size_t page)
{
    unsigned char state;
    check(mincore(base, page, &state) == 0, "mincore");
    return state & 1;
}

static void demand_zero(volatile unsigned char *base, size_t page)
{
    check(!resident((void *)base, page), "untouched backing must be nonresident");
    for (size_t i = 0; i < page; ++i)
        check(base[i] == 0, "first touch must read zero");
}

static void transfer_grants(int channel, int fds[2], size_t count,
                            int *executive_number, bool send_grants)
{
    union {
        struct cmsghdr alignment;
        char bytes[CMSG_SPACE(2 * sizeof(int))];
    } control = {0};
    struct iovec payload = { executive_number, sizeof(*executive_number) };
    struct msghdr message = {
        .msg_iov = &payload, .msg_iovlen = 1,
        .msg_control = control.bytes, .msg_controllen = sizeof(control.bytes),
    };
    size_t bytes = count * sizeof(*fds);
    struct cmsghdr *header = CMSG_FIRSTHDR(&message);
    if (send_grants) {
        message.msg_controllen = CMSG_SPACE(bytes);
        header->cmsg_level = SOL_SOCKET;
        header->cmsg_type = SCM_RIGHTS;
        header->cmsg_len = CMSG_LEN(bytes);
        memcpy(CMSG_DATA(header), fds, bytes);
        check(sendmsg(channel, &message, MSG_NOSIGNAL) == sizeof(*executive_number),
              "send page grants");
    } else {
        check(recvmsg(channel, &message, MSG_CMSG_CLOEXEC) == sizeof(*executive_number),
              "receive page grants");
        header = CMSG_FIRSTHDR(&message);
        check(!(message.msg_flags & (MSG_TRUNC | MSG_CTRUNC)) && header &&
              header->cmsg_level == SOL_SOCKET && header->cmsg_type == SCM_RIGHTS &&
              header->cmsg_len == CMSG_LEN(bytes) && !CMSG_NXTHDR(&message, header),
              "receive exactly the assigned backing handles");
        memcpy(fds, CMSG_DATA(header), bytes);
    }
}

static void acknowledge(int channel)
{
    check(send(channel, "+", 1, MSG_NOSIGNAL) == 1, "acknowledge root command");
}

static void await_ack(int channel)
{
    char ack;
    check(recv(channel, &ack, 1, 0) == 1 && ack == '+', "root must acknowledge");
}

static void command(int channel, enum operation operation, unsigned char value)
{
    struct command next = { operation, value };
    check(send(channel, &next, sizeof(next), MSG_NOSIGNAL) == sizeof(next),
          "send root command");
    await_ack(channel);
}

static void check_code(int (*entry)(void))
{
    check(entry() == 42, "shared immutable code remains executable");
}

static void run_root(struct root root, enum identity identity, int channel)
{
    bool direct = identity != A_CLIENT;
    size_t page = root.page;
    unsigned char signature = 0x10 + identity;
    volatile unsigned char *private = address(root, PRIVATE);
    volatile unsigned char *executive = address(root, EXECUTIVE);
    unsigned char *code = address(root, CODE);
    int (*entry)(void) = (int (*)(void))code;
    struct grant anonymous = { -1, PROT_READ | PROT_WRITE, page };
    struct sigaction handler = { .sa_handler = access_fault };
    sigemptyset(&handler.sa_mask);
    check(sigaction(SIGSEGV, &handler, NULL) == 0 && sigaction(SIGBUS, &handler, NULL) == 0,
          "install access fault recovery");

    int fds[2], executive_number;
    transfer_grants(channel, fds, direct ? 2 : 1, &executive_number, false);
    struct grant text = { fds[0], PROT_READ | PROT_EXEC, page };
    check(map_grant(root, PRIVATE * page, anonymous, 0, page, anonymous.rights) == 0,
          "map private demand-zero page");
    demand_zero(private, page);
    *private = signature;
    check(resident((void *)private, page), "modified private page must be resident");

    check(map_grant(root, CODE * page, text, 0, page, text.rights) == 0, "map shared code");
    check(map_grant(root, CODE * page, text, 0, page, PROT_WRITE) == EACCES,
          "grant denies writable code");
    check(map_grant(root, CODE * page, text, page, page, PROT_READ) == EINVAL &&
          map_grant(root, CODE * page, text, 1, page, PROT_READ) == EINVAL &&
          map_grant(root, CODE * page, text, 0, 0, PROT_READ) == EINVAL &&
          map_grant(root, SLOT_COUNT * page, text, 0, page, PROT_READ) == EINVAL,
          "grant rejects out-of-backing, misaligned, empty and out-of-arena mappings");
    check(mprotect(code, page, PROT_READ | PROT_WRITE) == -1 && errno == EACCES,
          "kernel denies upgrading the sealed shared code mapping");
    check(probe(code, true) == SIGSEGV, "direct store to code must fault");
    check_code(entry);
    if (!direct) {
        /* Only the numeric descriptor label, not the backing, was sent. */
        char path[96];
        snprintf(path, sizeof(path), "/proc/%ld/fd/%d", (long)getppid(), executive_number);
        check(open(path, O_RDONLY | O_CLOEXEC) == -1 && errno == EACCES,
              "protected root cannot acquire the broker's executive handle");
    } else {
        if (identity == A_DIRECT) {
            void *past_end = mmap(NULL, page, PROT_READ, MAP_SHARED, fds[1], (off_t)page);
            check(past_end != MAP_FAILED && probe(past_end, false) == SIGBUS,
                  "kernel rejects accesses past the backing extent");
            check(munmap(past_end, page) == 0, "release beyond-extent probe mapping");
        }
        struct grant data = { fds[1], PROT_READ | PROT_WRITE, page };
        check(map_grant(root, EXECUTIVE * page, data, 0, page, PROT_EXEC) == EACCES,
              "executive grant denies execute mapping");
        check(map_grant(root, EXECUTIVE * page, data, 0, page, data.rights) == 0,
              "map instance executive backing");
        check(close(fds[1]) == 0, "close mapped executive handle");
    }
    check(close(fds[0]) == 0, "close mapped code handle");
    check(*private == signature, "same root resumes after protection faults");
    acknowledge(channel);

    for (;;) {
        struct command next;
        check(recv(channel, &next, sizeof(next), 0) == sizeof(next), "receive root command");
        switch (next.operation) {
        case CHECK_PRIVATE:
            check(*private == next.value, "private bytes must be root-local");
            break;
        case REMAP_PRIVATE:
            check(*private == signature, "warm old translation before replacing it");
            check(map_grant(root, PRIVATE * page, anonymous, 0, page, anonymous.rights) == 0,
                  "replace private backing at the identical VA");
            demand_zero(private, page);
            *private = next.value;
            break;
        case WRITE_EXECUTIVE:
            check(direct, "write requires a direct executive grant");
            *executive = next.value;
            break;
        case CHECK_EXECUTIVE:
            if (direct)
                check(*executive == next.value, "instance executive value");
            else
                check(probe(executive, false) == SIGSEGV && probe(executive, true) == SIGSEGV,
                      "protected root cannot read or write the populated executive VA");
            break;
        case CRASH:
            check(signal(SIGSEGV, SIG_DFL) != SIG_ERR, "restore fatal protection faults");
            *(volatile unsigned char *)code = 0;
            check(false, "write to sealed text survived");
            break;
        case STOP: {
            check(madvise((void *)private, page, MADV_DONTNEED) == 0, "discard private page");
            demand_zero(private, page);
            check(munmap(root.base, SLOT_COUNT * page) == 0, "release root arena");
            unsigned char state;
            check(mincore(root.base, page, &state) == -1 && errno == ENOMEM,
                  "released arena must not retain a mapping");
            if (direct)
                check(probe(executive, false) == SIGSEGV, "executive access revoked on teardown");
            acknowledge(channel);
            return;
        }
        default:
            check(false, "unknown root command");
        }
        check_code(entry);
        acknowledge(channel);
    }
}

static int backing(const char *name, size_t size, const void *code, size_t code_size)
{
    int fd = memfd_create(name, MFD_CLOEXEC | MFD_ALLOW_SEALING);
    check(fd >= 0 && ftruncate(fd, (off_t)size) == 0, "create one-page backing");
    if (code)
        check(pwrite(fd, code, code_size, 0) == (ssize_t)code_size, "initialize code backing");
    int seals = F_SEAL_GROW | F_SEAL_SHRINK | F_SEAL_SEAL;
    check(fcntl(fd, F_ADD_SEALS, seals | (code ? F_SEAL_WRITE : 0)) == 0, "seal backing");
    check(ftruncate(fd, (off_t)(2 * size)) == -1 && errno == EPERM, "kernel bounds the backing");
    if (code)
        check(pwrite(fd, code, code_size, 0) == -1 && errno == EPERM, "kernel seals code bytes");
    return fd;
}

static void finish_root(int channel, pid_t pid)
{
    command(channel, STOP, 0);
    check(close(channel) == 0, "close root channel");
    int status;
    check(waitpid(pid, &status, 0) == pid && WIFEXITED(status) && WEXITSTATUS(status) == 0,
          "root must exit cleanly");
}

static void reclaim(int fd, size_t page, unsigned char old)
{
    unsigned char *view = mmap(NULL, page, PROT_READ, MAP_SHARED, fd, 0);
    check(view != MAP_FAILED && *view == old, "owned executive backing outlives the roots");
    check(fallocate(fd, FALLOC_FL_PUNCH_HOLE | FALLOC_FL_KEEP_SIZE, 0, (off_t)page) == 0,
          "reclaim executive backing page");
    demand_zero(view, page);
    check(munmap(view, page) == 0 && close(fd) == 0, "release reclaimed backing");
}

int main(void)
{
    long pagesize = sysconf(_SC_PAGESIZE);
    check(pagesize > 0, "query page size");
    struct root root = { .page = (size_t)pagesize };
    size_t arena = SLOT_COUNT * root.page;
    root.base = mmap(NULL, arena, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    check(root.base != MAP_FAILED, "reserve equal VAs before fork");
    check(prctl(PR_SET_DUMPABLE, 0L, 0L, 0L, 0L) == 0, "deny peer procfs and ptrace access");

    int channels[ROOT_COUNT][2];
    pid_t pids[ROOT_COUNT];
    for (int i = 0; i < ROOT_COUNT; ++i)
        check(socketpair(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0, channels[i]) == 0,
              "create dedicated grant channel");
    for (int i = 0; i < ROOT_COUNT; ++i) {
        pids[i] = fork();
        check(pids[i] >= 0, "fork process root");
        if (pids[i] == 0) {
            for (int j = 0; j < ROOT_COUNT; ++j) {
                check(close(channels[j][0]) == 0, "close broker channel in root");
                if (j != i)
                    check(close(channels[j][1]) == 0, "close other root channel");
            }
            run_root(root, i, channels[i][1]);
            _exit(0);
        }
    }
    for (int i = 0; i < ROOT_COUNT; ++i)
        check(close(channels[i][1]) == 0, "close root channel in broker");
    check(munmap(root.base, arena) == 0, "broker does not use the root arena");

    /* No root inherited any backing descriptor or a populated arena. */
    const unsigned char return_42[] = { 0xf3, 0x0f, 0x1e, 0xfa, 0xb8, 42, 0, 0, 0, 0xc3 };
    int text = backing("immutable-code", root.page, return_42, sizeof(return_42));
    int a = backing("executive-a", root.page, NULL, 0);
    int b = backing("executive-b", root.page, NULL, 0);
    for (int i = 0; i < ROOT_COUNT; ++i) {
        int fds[2] = { text, i == B_DIRECT ? b : a };
        transfer_grants(channels[i][0], fds, i == A_CLIENT ? 1 : 2, &fds[1], true);
        await_ack(channels[i][0]);
    }
    check(close(text) == 0, "code mappings keep sealed backing live without handles");

    command(channels[A_DIRECT][0], CHECK_EXECUTIVE, 0);
    command(channels[A_DIRECT][0], WRITE_EXECUTIVE, 0xa1);
    command(channels[A_CLIENT][0], CHECK_EXECUTIVE, 0);
    command(channels[A_PEER][0], CHECK_EXECUTIVE, 0xa1);
    command(channels[B_DIRECT][0], CHECK_EXECUTIVE, 0);
    command(channels[B_DIRECT][0], WRITE_EXECUTIVE, 0xb1);
    command(channels[A_PEER][0], CHECK_EXECUTIVE, 0xa1);
    command(channels[A_PEER][0], WRITE_EXECUTIVE, 0xa2);
    command(channels[A_DIRECT][0], CHECK_EXECUTIVE, 0xa2);

    command(channels[A_DIRECT][0], REMAP_PRIVATE, 0x71);
    command(channels[A_DIRECT][0], CHECK_PRIVATE, 0x71);
    for (int i = A_PEER; i < ROOT_COUNT; ++i)
        command(channels[i][0], CHECK_PRIVATE, 0x10 + i);

    /* Kill one direct root by an unhandled protection fault. No cooperative
     * close or unmap: the peer must retain its data and the broker must still
     * be able to reclaim the last page after the surviving roots exit. */
    struct command crash = { CRASH, 0 };
    int status;
    check(send(channels[A_DIRECT][0], &crash, sizeof(crash), MSG_NOSIGNAL) == sizeof(crash),
          "request fatal write to sealed code");
    check(waitpid(pids[A_DIRECT], &status, 0) == pids[A_DIRECT] &&
          WIFSIGNALED(status) && WTERMSIG(status) == SIGSEGV, "fault must be confined to root");
    check(close(channels[A_DIRECT][0]) == 0, "close failed root channel");
    command(channels[A_PEER][0], CHECK_EXECUTIVE, 0xa2);
    command(channels[B_DIRECT][0], CHECK_EXECUTIVE, 0xb1);
    finish_root(channels[A_PEER][0], pids[A_PEER]);
    finish_root(channels[A_CLIENT][0], pids[A_CLIENT]);
    reclaim(a, root.page, 0xa2);
    command(channels[B_DIRECT][0], CHECK_EXECUTIVE, 0xb1);
    finish_root(channels[B_DIRECT][0], pids[B_DIRECT]);
    reclaim(b, root.page, 0xb1);
    puts("PASS: four fork roots, same-VA private isolation, instance-shared executive grants,");
    puts("      protected executive denial, immutable shared code, bounds, demand zero,");
    puts("      in-root fault recovery, clean remap, fatal root isolation and backing reclaim");
    return 0;
}
