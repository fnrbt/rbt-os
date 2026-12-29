/* Runs probe_fast.S's NtQueryPerformanceCounter entry, as packed, at its own address, and
 * boot.c's RbtQueryPerformanceCounter. qpc_test.py supplies both, and SERVICE.
 *
 * Seccomp turns every syscall from the packed page, and the executive's calls 0x66 and
 * 0x62, into SIGSYS, so none of them reaches Linux and each one is counted. The answers
 * given here are only markers: nothing is claimed about the real services or their cost.
 * The rest of the ring is not mapped, so touching it is fatal. */
#define _GNU_SOURCE
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <pthread.h>
#include <sched.h>
#include <setjmp.h>
#include <signal.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <sys/prctl.h>
#include <time.h>
#include <ucontext.h>
#include <unistd.h>

static const char *volatile current = "setup";
#define CHECK(condition) \
    do { \
        if (!(condition)) { \
            fprintf(stderr, "%s:%d: %s: %s\n", __FILE__, __LINE__, current, #condition); \
            exit(1); \
        } \
    } while (0)

/* boot.c's functions, with the types that they use. */
typedef uint32_t ULONG;
typedef uint64_t ULONG64;
typedef int64_t LONG64;
typedef union { LONG64 QuadPart; } LARGE_INTEGER, *PLARGE_INTEGER;
#define NTAPI __attribute__((ms_abi))
#define DECLSPEC_NORETURN __attribute__((noreturn))
#include "production.inc"

#define PAGE      0x1000ull
#define FAST      0x80017ff000ull
#define DIRECT_IP (FAST + 12)       /* After .Ldirect's syscall. */
#define COUNTER   0x610             /* The two stores, and where a fault at either resumes. */
#define FREQUENCY 0x620
#define FALLBACK  0x630
#define STATUS    0x800c002000ull
#define OUTPUT    0x8100000000ull   /* Two pages. */
#define QPC1      0x31435051u
#define MAX_AGE   5000
#define MARKER    0x5eed0001ull     /* The answer to a direct call. */
#define FILL      0xa5a5a5a5a5a5a5a5ull
#define TRAP_FLAG 0x100

struct clock {
    uint64_t sequence, origin, rate, slice;
    uint32_t version, zero;
    int64_t floor;
};
_Static_assert(offsetof(struct clock, version) == 96 - 64 && offsetof(struct clock, floor) == 104 - 64, "clock ABI");
#define CLOCK ((volatile struct clock *)(STATUS + 64))

struct pair { uint64_t count, frequency; };
#define OUT ((volatile struct pair *)OUTPUT)

/* What NTDLL's veneer does: the service in EAX, then a jump. R11 is volatile. */
#define TEXT_(x) #x
#define TEXT(x) TEXT_(x)
__asm__(".pushsection .text\n"
        ".globl qpc\n"
        "qpc:\n"
        "    mov $" TEXT(SERVICE) ", %eax\n"
        "    movabs $0x80017ff400, %r11\n"
        "    jmp *%r11\n"
        ".popsection\n");
extern uint64_t NTAPI qpc(uint64_t count, uint64_t frequency);

/* What this thread's signal handlers saw since seen was cleared. */
static _Thread_local volatile struct {
    uint64_t direct, rip, rax, r10, rdx;    /* Syscalls from the page, and the last one. */
    uint64_t faults, fault_at, samples;     /* Refused stores, and scripted RDTSCs. */
} seen;

/* What the next RDTSC in the entry reads, and what happens while it does. */
enum change { KEEP, NEXT_SLICE, WRAPPED_SLICE, RETIRE, PROTECT };
static volatile uint64_t sample;
static volatile enum change change;

static struct {
    volatile LONG64 reply;
    volatile uint64_t calls, word, exits, status;
    sigjmp_buf exit;
} executive;

static _Noreturn void unexpected(int signal, const greg_t *r)
{
    dprintf(2, "qpc_test: %s: unexpected signal %d at rip=%llx rax=%llx rdi=%llx\n", current, signal,
            (unsigned long long)r[REG_RIP], (unsigned long long)r[REG_RAX], (unsigned long long)r[REG_RDI]);
    _exit(1);
}

/* Seccomp has restored RAX, so it still holds the service number. */
static void on_syscall(int signal, siginfo_t *info, void *context)
{
    greg_t *r = ((ucontext_t *)context)->uc_mcontext.gregs;
    if (info->si_code != 1) unexpected(signal, r);  /* SYS_SECCOMP, which not every libc names. */
    if ((uint64_t)r[REG_RIP] - FAST < PAGE) {
        ++seen.direct;
        seen.rip = r[REG_RIP];
        seen.rax = r[REG_RAX];
        seen.r10 = r[REG_R10];
        seen.rdx = r[REG_RDX];
        r[REG_RAX] = MARKER;
    } else if (r[REG_RAX] == 0x66) {
        ++executive.calls;
        executive.word = r[REG_RDI];
        r[REG_RAX] = executive.reply;
    } else if (r[REG_RAX] == 0x62) {
        ++executive.exits;
        executive.status = r[REG_RDI];
        siglongjmp(executive.exit, 1);
    } else {
        unexpected(signal, r);
    }
}

static void on_fault(int signal, siginfo_t *info, void *context)
{
    greg_t *r = ((ucontext_t *)context)->uc_mcontext.gregs;
    uint64_t at = (uint64_t)r[REG_RIP] - FAST;
    if (at >= 0x400 && at < COUNTER && *(const volatile uint16_t *)(FAST + at) == 0x310f) { /* RDTSC */
        ++seen.samples;
        r[REG_RAX] = (uint32_t)sample;
        r[REG_RDX] = sample >> 32;
        r[REG_RIP] += 2;
        if (change == NEXT_SLICE) {
            CLOCK->rate = 1;
            ++CLOCK->sequence;
        }
        if (change == WRAPPED_SLICE) CLOCK->sequence += 1ull << 32;
        if (change == RETIRE) CLOCK->version = 0;
        if (change == PROTECT) r[REG_EFL] |= TRAP_FLAG;
    } else if ((at == COUNTER && info->si_addr == (void *)r[REG_RCX]) ||
               (at == FREQUENCY && info->si_addr == (void *)r[REG_R9])) {
        ++seen.faults;
        seen.fault_at = at;
        r[REG_RIP] = FAST + FALLBACK;   /* As RbtSplitFault does. */
    } else {
        unexpected(signal, r);
    }
}

/* PROTECT single-steps the entry up to its second store, then forbids that store. */
static void on_step(int signal, siginfo_t *info, void *context)
{
    greg_t *r = ((ucontext_t *)context)->uc_mcontext.gregs;
    (void)info;
    if (change != PROTECT) unexpected(signal, r);
    if ((uint64_t)r[REG_RIP] != FAST + FREQUENCY) return;
    if (mprotect((void *)OUTPUT, PAGE, PROT_READ)) unexpected(signal, r);
    r[REG_EFL] &= ~TRAP_FLAG;
}

static void handle(int signal, void (*handler)(int, siginfo_t *, void *))
{
    struct sigaction action = { .sa_sigaction = handler, .sa_flags = SA_SIGINFO };
    CHECK(!sigaction(signal, &action, NULL));
}

static void filter_syscalls(void)
{
    struct sock_filter code[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 1, 0),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
        /* Anything from the packed page, whatever its number. */
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, instruction_pointer) + 4),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, FAST >> 32, 0, 3),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, instruction_pointer)),
        BPF_STMT(BPF_ALU | BPF_AND | BPF_K, 0xfffff000),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, (uint32_t)FAST, 3, 0),
        /* The executive's two. To Linux they are getuid and getrusage, unused here. */
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, 0x66, 1, 0),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, 0x62, 0, 1),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_TRAP),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW),
    };
    struct sock_fprog program = { sizeof(code) / sizeof(code[0]), code };
    CHECK(!prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0));
    CHECK(!prctl(PR_SET_SECCOMP, SECCOMP_MODE_FILTER, &program));
}

static void map(uint64_t at, uint64_t size)
{
    void *p = mmap((void *)at, size, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    CHECK(p == (void *)at);
}

static void setup(const char *path)
{
    map(FAST, PAGE);
    map(STATUS, PAGE);
    map(OUTPUT, 2 * PAGE);
    FILE *file = fopen(path, "rb");
    CHECK(file && fread((void *)FAST, 1, PAGE, file) == PAGE && !fclose(file));
    CHECK(!mprotect((void *)FAST, PAGE, PROT_READ | PROT_EXEC));
    handle(SIGSYS, on_syscall);
    handle(SIGSEGV, on_fault);
    handle(SIGTRAP, on_step);
    filter_syscalls();
}

/* ---- The entry, with chosen TSC values ---- */

#define ORIGIN 1000ull
#define RATE   3000ull
#define AT(us) (ORIGIN + (us) * RATE)
#define DIRECT -1

static void clear_seen(void)
{
    seen.direct = seen.faults = seen.samples = 0;
}

static void fill(void)
{
    for (unsigned i = 0; i < 2 * PAGE / sizeof(struct pair); ++i) OUT[i] = (struct pair){ FILL, FILL };
}

static void check_untouched(void)
{
    for (unsigned i = 0; i < PAGE / sizeof(struct pair); ++i) CHECK(OUT[i].count == FILL && OUT[i].frequency == FILL);
}

/* RDTSC faults only during the call: the vDSO's clocks use it too. */
static uint64_t scripted(uint64_t count, uint64_t frequency, uint64_t tsc, enum change during)
{
    sample = tsc;
    change = during;
    clear_seen();
    CHECK(!prctl(PR_SET_TSC, PR_TSC_SIGSEGV, 0, 0, 0));
    uint64_t status = qpc(count, frequency);
    CHECK(!prctl(PR_SET_TSC, PR_TSC_ENABLE, 0, 0, 0));
    change = KEEP;
    return status;
}

/* The call went direct exactly once, with the caller's service and arguments. */
static void check_direct(uint64_t status, uint64_t count, uint64_t frequency)
{
    CHECK(status == MARKER && seen.direct == 1 && seen.rip == DIRECT_IP);
    CHECK(seen.rax == SERVICE && seen.r10 == count && seen.rdx == frequency);
}

static const struct {
    const char *name;
    struct clock clock;
    uint64_t tsc;
    enum change during;
    int64_t expected;
    unsigned samples;
} times[] = {
#define CASE(name, sequence, origin, rate, slice, version, floor, tsc, during, expected, samples) \
    { name, { sequence, origin, rate, slice, version, 0, floor }, tsc, during, expected, samples }
#define PLAIN(name, slice, floor, tsc, expected) \
    CASE(name, 7, ORIGIN, RATE, slice, QPC1, floor, tsc, KEEP, expected, 1)
    PLAIN("truncated quotient", AT(100), 0, AT(101) + RATE - 1, 101),
    PLAIN("age zero", AT(100), 0, AT(100), 100),
    PLAIN("sample before slice", AT(100), 0, AT(100) - 1, DIRECT),
    PLAIN("oldest sample", AT(100), 0, AT(100 + MAX_AGE), 100 + MAX_AGE),
    PLAIN("stale sample", AT(100), 0, AT(100 + MAX_AGE) + 1, DIRECT),
    PLAIN("sample at origin", ORIGIN, 0, ORIGIN, 0),
    CASE("sample before origin", 7, AT(100) + 1, RATE, AT(100), QPC1, 0, AT(100), KEEP, DIRECT, 1),
    PLAIN("below floor", AT(100), 500, AT(101), 500),
    PLAIN("at floor", AT(100), 101, AT(101), 101),
    PLAIN("above floor", AT(100), 100, AT(101), 101),
    PLAIN("negative floor", AT(100), -1, AT(101), 101),
    PLAIN("before 2^30", AT((1ull << 30) - 1), 0, AT(1ull << 30) - 1, (1ll << 30) - 1),
    PLAIN("carry into 2^30", AT((1ull << 30) - 1), 0, AT(1ull << 30), 1ll << 30),
    PLAIN("before 2^32", AT((1ull << 32) - 1), 0, AT(1ull << 32) - 1, (1ll << 32) - 1),
    PLAIN("carry into 2^32", AT((1ull << 32) - 1), 0, AT(1ull << 32), 1ll << 32),
    PLAIN("above 2^40", AT(1ull << 40), 0, AT((1ull << 40) + 7), (1ll << 40) + 7),
    PLAIN("floor above 2^32", AT(100), (1ll << 32) + 9, AT(101), (1ll << 32) + 9),
    CASE("lowest rate", 7, 10, 1, 20, QPC1, 0, 30, KEEP, 20, 1),
    CASE("highest rate", 7, 0, 1000000, 5000000, QPC1, 0, 7999999, KEEP, 7, 1),
    CASE("zero rate", 7, 0, 0, 20, QPC1, 0, 20, KEEP, DIRECT, 1),
    CASE("excessive rate", 7, 0, 1000001, 5000000, QPC1, 0, 7000000, KEEP, DIRECT, 1),
    CASE("negative rate", 7, 0, ~0ull, 20, QPC1, 0, 20, KEEP, DIRECT, 1),
    CASE("wide sequence", 1ull << 32, ORIGIN, RATE, AT(100), QPC1, 0, AT(101), KEEP, 101, 1),
    CASE("unavailable", 0, ORIGIN, RATE, AT(100), QPC1, 0, AT(101), KEEP, DIRECT, 0),
    CASE("no version", 7, ORIGIN, RATE, AT(100), 0, 0, AT(101), KEEP, DIRECT, 0),
    CASE("other version", 7, ORIGIN, RATE, AT(100), QPC1 + 1, 0, AT(101), KEEP, DIRECT, 0),
    CASE("new slice while sampling", 7, ORIGIN, RATE, AT(100), QPC1, 0, AT(100), NEXT_SLICE, DIRECT, 1),
    CASE("only the high sequence changes", 7, ORIGIN, RATE, AT(100), QPC1, 0, AT(101), WRAPPED_SLICE, DIRECT, 1),
    CASE("retired while sampling", 7, ORIGIN, RATE, AT(100), QPC1, 0, AT(101), RETIRE, DIRECT, 1),
};

static void test_times(void)
{
    uint64_t count = OUTPUT, frequency = OUTPUT + 8;
    for (unsigned i = 0; i < sizeof(times) / sizeof(times[0]); ++i) {
        current = times[i].name;
        *CLOCK = times[i].clock;
        fill();
        uint64_t status = scripted(count, frequency, times[i].tsc, times[i].during);
        CHECK(seen.samples == times[i].samples && !seen.faults);
        if (times[i].expected == DIRECT) {
            check_direct(status, count, frequency);
        } else {
            CHECK(status == 0 && !seen.direct);
            CHECK(OUT[0].count == (uint64_t)times[i].expected && OUT[0].frequency == 1000000);
            OUT[0] = (struct pair){ FILL, FILL };
        }
        check_untouched();
    }
}

static void good_clock(void)
{
    *CLOCK = (struct clock){ 7, ORIGIN, RATE, AT(100), QPC1, 0, 0 };
}

/* Pointers that the entry must refuse before it samples or stores anything. */
static void test_pointers(void)
{
    static const struct { const char *name; uint64_t count, frequency; } bad[] = {
        { "no frequency", OUTPUT, 0 },
        { "no counter", 0, OUTPUT },
        { "no outputs", 0, 0 },
        { "one output twice", OUTPUT, OUTPUT },
        { "unaligned counter", OUTPUT + 1, OUTPUT + 16 },
        { "unaligned frequency", OUTPUT, OUTPUT + 12 },
        { "counter across pages", OUTPUT + PAGE - 4, OUTPUT },
        { "frequency on an inaccessible page", OUTPUT + PAGE - 8, OUTPUT + PAGE },
        { "counter on an inaccessible page", OUTPUT + PAGE, OUTPUT + PAGE - 8 },
        { "ring control", 0x800c000100, 0x800c000108 },
        { "clock", STATUS + 64, STATUS + 72 },
        { "executive", 0x8000100000, 0x8000100008 },
        { "above the clients", 0x8300000000, 0x8300000008 },
        { "low memory", 0x10000, 0x10008 },
        { "negative", -16ull, -8ull },
    };
    good_clock();
    fill();
    CHECK(!mprotect((void *)(OUTPUT + PAGE), PAGE, PROT_NONE));
    for (unsigned i = 0; i < sizeof(bad) / sizeof(bad[0]); ++i) {
        current = bad[i].name;
        check_direct(scripted(bad[i].count, bad[i].frequency, AT(101), KEEP), bad[i].count, bad[i].frequency);
        CHECK(!seen.samples && !seen.faults && CLOCK->sequence == 7 && CLOCK->origin == ORIGIN);
        check_untouched();
    }
    CHECK(!mprotect((void *)(OUTPUT + PAGE), PAGE, PROT_READ | PROT_WRITE));

    /* The edges of each client range, in 2 MiB units. Nothing is mapped at any of these,
     * so an address that the entry accepts shows itself by one refused store. */
    static const struct { uint64_t unit; int client; } edges[] = {
        { 9, 0 }, { 10, 1 }, { 31, 1 }, { 32, 0 }, { 51, 0 }, { 52, 1 }, { 95, 1 }, { 96, 0 },
        { 128, 0 }, { 129, 1 }, { 509, 1 }, { 510, 0 }, { 2047, 0 }, { 2048, 1 }, { 6143, 1 }, { 6144, 0 },
    };
    current = "client range edges";
    for (unsigned i = 0; i < sizeof(edges) / sizeof(edges[0]); ++i) {
        uint64_t at = 0x8000000000ull + (edges[i].unit << 21) + 0x10000;
        check_direct(scripted(at, at + 8, AT(101), KEEP), at, at + 8);
        CHECK(seen.faults == (uint64_t)edges[i].client && seen.samples == (uint64_t)edges[i].client);
        CHECK(!edges[i].client || seen.fault_at == COUNTER);
    }
}

static void test_faults(void)
{
    uint64_t count = OUTPUT, frequency = OUTPUT + 8;
    good_clock();
    fill();
    current = "read-only outputs";
    CHECK(!mprotect((void *)OUTPUT, PAGE, PROT_READ));
    check_direct(scripted(count, frequency, AT(101), KEEP), count, frequency);
    CHECK(seen.faults == 1 && seen.fault_at == COUNTER);
    check_untouched();
    CHECK(!mprotect((void *)OUTPUT, PAGE, PROT_READ | PROT_WRITE));

    /* The counter is already stored by then. The direct call overwrites it. */
    current = "protected between the stores";
    check_direct(scripted(count, frequency, AT(101), PROTECT), count, frequency);
    CHECK(seen.faults == 1 && seen.fault_at == FREQUENCY);
    CHECK(OUT[0].count == 101 && OUT[0].frequency == FILL);
    CHECK(!mprotect((void *)OUTPUT, PAGE, PROT_READ | PROT_WRITE));
}

/* ---- The executive's own counter ---- */

static void test_executive(void)
{
    static const LONG64 replies[] = { 0, 1ll << 30, (1ll << 32) + 7, INT64_MAX };
    current = "executive";
    for (unsigned i = 0; i < 2 * sizeof(replies) / sizeof(replies[0]); ++i) {
        LARGE_INTEGER frequency = { -1 };
        executive.reply = replies[i / 2];
        executive.calls = 0;
        LARGE_INTEGER count = RbtQueryPerformanceCounter(i % 2 ? NULL : &frequency);
        CHECK(count.QuadPart == replies[i / 2] && frequency.QuadPart == (i % 2 ? -1 : 1000000));
        CHECK(executive.calls == 1 && executive.word == 0x39000004 && !executive.exits);
    }
    current = "executive refusal";
    executive.reply = -5;
    /* It must not return: the exit call comes back here instead. */
    if (!sigsetjmp(executive.exit, 1)) RbtQueryPerformanceCounter(NULL);
    CHECK(executive.exits == 1 && executive.status == 109);
}

/* ---- The entry, with this host's TSC ---- */

enum { BATCH = 64, BATCHES = 64, THREADS = 4, ROUNDS = 64 };
_Static_assert(THREADS * BATCH * sizeof(struct pair) <= PAGE, "outputs");
struct tally { uint64_t fast, direct, ns; };
static uint64_t live_origin, live_rate;
static int64_t live_limit;      /* No valid count in this slice exceeds it. */
static cpu_set_t cpus;
static pthread_barrier_t go, done;

static uint64_t nanos(void)
{
    struct timespec t;
    CHECK(!clock_gettime(CLOCK_MONOTONIC_RAW, &t));
    return t.tv_sec * 1000000000ull + t.tv_nsec;
}

static uint64_t ticks(void)
{
    uint32_t low, high;
    __asm__ volatile("lfence\n\trdtsc\n\tlfence" : "=a"(low), "=d"(high) : : "memory");
    return (uint64_t)high << 32 | low;
}

static void rest(void)
{
    struct timespec t = { 0, 20000000 };
    CHECK(!nanosleep(&t, NULL));
}

/* Both clocks at one moment: the tightest of several tries, to avoid preemption. */
static void moment(uint64_t *tsc, uint64_t *ns)
{
    uint64_t best = UINT64_MAX;
    for (int i = 0; i < 64; ++i) {
        uint64_t before = ticks(), now = nanos(), width = ticks() - before;
        if (width >= best) continue;
        best = width;
        *tsc = before + width / 2;
        *ns = now;
    }
}

static void calibrate(void)
{
    uint64_t tsc = 0, ns = 0, end;
    moment(&live_origin, &end);
    uint64_t start = end;
    rest();
    moment(&tsc, &ns);
    CHECK(tsc > live_origin && ns > start);
    live_rate = ((tsc - live_origin) * 1000 + (ns - start) / 2) / (ns - start);
    CHECK(live_rate >= 1 && live_rate <= 1000000);
}

/* Start a slice, as the kernel does while no client runs. */
static void publish(int64_t floor)
{
    uint64_t now = ticks();
    int64_t last = (now - live_origin) / live_rate + MAX_AGE;
    live_limit = last > floor ? last : floor;
    *CLOCK = (struct clock){ CLOCK->sequence + 1, live_origin, live_rate, now, QPC1, 0, floor };
}

static void pin(int nth)
{
    cpu_set_t one;
    CPU_ZERO(&one);
    nth %= CPU_COUNT(&cpus);
    for (int cpu = 0; cpu < CPU_SETSIZE; ++cpu)
        if (CPU_ISSET(cpu, &cpus) && !nth--) CPU_SET(cpu, &one);
    CHECK(!sched_setaffinity(0, sizeof(one), &one));
}

/* Preemption can make a call stale, which is no error: it must then have gone direct and
 * left its outputs alone. Every call is counted as what it was. */
static void batch(volatile struct pair *out, int64_t *last, struct tally *tally)
{
    uint64_t status[BATCH], direct = 0;
    for (int i = 0; i < BATCH; ++i) out[i] = (struct pair){ FILL, FILL };
    clear_seen();
    uint64_t start = nanos();
    for (int i = 0; i < BATCH; ++i) status[i] = qpc((uint64_t)&out[i].count, (uint64_t)&out[i].frequency);
    tally->ns += nanos() - start;
    for (int i = 0; i < BATCH; ++i) {
        if (status[i] == MARKER) {
            CHECK(out[i].count == FILL && out[i].frequency == FILL);
            ++direct;
            continue;
        }
        int64_t count = out[i].count;
        CHECK(status[i] == 0 && out[i].frequency == 1000000 && count >= *last && count <= live_limit);
        *last = count;
    }
    CHECK(seen.direct == direct && !seen.faults && !seen.samples);
    tally->direct += direct;
    tally->fast += BATCH - direct;
}

static int64_t live_count(int64_t floor)
{
    for (int slices = 0;; ++slices) {
        CHECK(slices < 100);
        publish(floor);
        if (qpc(OUTPUT, OUTPUT + 8) == 0) return OUT[0].count;
    }
}

static int64_t test_live(void)
{
    struct tally warm = { 0 }, tally = { 0 };
    int64_t last = 0;
    current = "live clock";
    pin(0);
    calibrate();
    publish(0);
    batch(OUT, &last, &warm);
    for (int i = 0; i < BATCHES; ++i) {
        publish(last);
        batch(OUT, &last, &tally);
    }
    CHECK(tally.fast + tally.direct == BATCH * BATCHES && tally.fast >= tally.direct);
    printf("live: %llu ticks/us; %d paired queries: %llu without a syscall, %llu direct; %.1f ns each on average\n",
           (unsigned long long)live_rate, BATCH * BATCHES, (unsigned long long)tally.fast,
           (unsigned long long)tally.direct, (double)tally.ns / (BATCH * BATCHES));

    /* The unit really is 1 us. The host's clock brackets both counts, within 1%. */
    current = "live frequency";
    uint64_t a = nanos();
    int64_t first = live_count(last);
    uint64_t b = nanos();
    rest();
    uint64_t c = nanos();
    last = live_count(first);
    uint64_t d = nanos();
    double us = last - first, least = (c - b) / 1000.0, most = (d - a) / 1000.0;
    CHECK(us >= least * 0.99 - 2 && us <= most * 1.01 + 2);
    printf("live: %.0f counts in %.0f..%.0f us of the host's clock\n", us, least, most);
    return last;
}

struct caller { pthread_t thread; int index; struct tally tally; };

static void *call_concurrently(void *argument)
{
    struct caller *caller = argument;
    int64_t last = 0;
    pin(caller->index);
    for (int i = 0; i < ROUNDS; ++i) {
        pthread_barrier_wait(&go);
        batch(OUT + caller->index * BATCH, &last, &caller->tally);
        pthread_barrier_wait(&done);
    }
    return NULL;
}

/* One slice for all threads, renewed only while none of them is in the entry. */
static void test_concurrent(int64_t floor)
{
    struct caller callers[THREADS] = { 0 };
    struct tally sum = { 0 };
    current = "concurrent callers";
    CHECK(!pthread_barrier_init(&go, NULL, THREADS + 1) && !pthread_barrier_init(&done, NULL, THREADS + 1));
    for (int i = 0; i < THREADS; ++i) {
        callers[i].index = i;
        CHECK(!pthread_create(&callers[i].thread, NULL, call_concurrently, &callers[i]));
    }
    for (int i = 0; i < ROUNDS; ++i) {
        publish(floor);
        pthread_barrier_wait(&go);
        pthread_barrier_wait(&done);
    }
    for (int i = 0; i < THREADS; ++i) {
        CHECK(!pthread_join(callers[i].thread, NULL));
        CHECK(callers[i].tally.fast);
        sum.fast += callers[i].tally.fast;
        sum.direct += callers[i].tally.direct;
    }
    CHECK(sum.fast + sum.direct == THREADS * ROUNDS * BATCH);
    printf("concurrent: %d threads on %d CPUs, %d paired queries: %llu without a syscall, %llu direct\n", THREADS,
           CPU_COUNT(&cpus) < THREADS ? CPU_COUNT(&cpus) : THREADS, THREADS * ROUNDS * BATCH,
           (unsigned long long)sum.fast, (unsigned long long)sum.direct);
}

int main(int argc, char **argv)
{
    CHECK(argc == 2);
    CHECK(!sched_getaffinity(0, sizeof(cpus), &cpus));
    setup(argv[1]);
    test_times();
    test_pointers();
    test_faults();
    test_executive();
    test_concurrent(test_live());
    puts("PASS: QPC times, pointers, store faults, executive call, live clock and concurrent callers");
    return 0;
}
