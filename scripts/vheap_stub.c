// Run os/stubs.fs's stubHeapFaultTemplate (argv[1]) in ring 3. IRETQ to the
// same privilege level is legal there; MOV RDI, CR2 is not, so SIGSEGV supplies
// it. The LAPIC id register is an ordinary page at its fixed address.
#define _GNU_SOURCE
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <ucontext.h>

static uint8_t *code;
static uint64_t table[256], seen_cr2, seen_error, seen_align, calls, answer;
static const uint64_t cr2 = 0x180000001238;
uint64_t in[16], out[16], frame_error, panicked, saved_sp, old_error;
uint8_t xin[16][16] __attribute__((aligned(16))), xout[16][16] __attribute__((aligned(16)));
void *entry;

static void on_segv(int sig, siginfo_t *info, void *arg) {
    ucontext_t *u = arg;
    uint8_t *pc = (uint8_t *)u->uc_mcontext.gregs[REG_RIP];
    if (memcmp(pc, "\x0f\x20\xd7", 3)) { signal(SIGSEGV, SIG_DFL); return; }
    u->uc_mcontext.gregs[REG_RDI] = cr2;
    u->uc_mcontext.gregs[REG_RIP] += 3;
}

// Destroys everything a SysV callee may.
uint64_t handler_c(uint64_t a, uint64_t error, uint64_t sp) {
    seen_cr2 = a; seen_error = error; seen_align = sp & 15; calls++;
    return answer;
}
void handler(void);
asm(".globl handler\nhandler:\n mov %rsp,%rdx\n sub $8,%rsp\n call handler_c\n add $8,%rsp\n"
    " mov $-1,%rcx\n mov %rcx,%rdx\n mov %rcx,%rsi\n mov %rcx,%rdi\n mov %rcx,%r8\n mov %rcx,%r9\n"
    " mov %rcx,%r10\n mov %rcx,%r11\n pcmpeqd %xmm0,%xmm0\n movdqa %xmm0,%xmm7\n movdqa %xmm0,%xmm15\n ret");

// Load all registers, push the CPU's #PF frame, enter the stub. Both the
// resumed instruction and the previous gate store the registers they see.
void fault(void);
asm(".globl fault\nfault:\n push %rbx\n push %rbp\n push %r12\n push %r13\n push %r14\n push %r15\n"
    " mov %rsp,saved_sp(%rip)\n"
    " mov %ss,%eax\n push %rax\n push saved_sp(%rip)\n pushfq\n orq $0x400,(%rsp)\n mov %cs,%eax\n push %rax\n"
    " lea resumed(%rip),%rax\n push %rax\n push frame_error(%rip)\n"
    ".irp n,0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15\n movdqa xin+16*\\n(%rip),%xmm\\n\n.endr\n"
    " std\n"
    " mov in+0(%rip),%rax\n mov in+8(%rip),%rcx\n mov in+16(%rip),%rdx\n mov in+24(%rip),%rbx\n"
    " mov in+40(%rip),%rbp\n mov in+48(%rip),%rsi\n mov in+56(%rip),%rdi\n mov in+64(%rip),%r8\n"
    " mov in+72(%rip),%r9\n mov in+80(%rip),%r10\n mov in+88(%rip),%r11\n mov in+96(%rip),%r12\n"
    " mov in+104(%rip),%r13\n mov in+112(%rip),%r14\n mov in+120(%rip),%r15\n"
    " jmp *entry(%rip)\n"
    ".globl previous\nprevious:\n movq $1,panicked(%rip)\n popq old_error(%rip)\n iretq\n"
    "resumed:\n"
    " mov %rax,out+0(%rip)\n mov %rcx,out+8(%rip)\n mov %rdx,out+16(%rip)\n mov %rbx,out+24(%rip)\n"
    " mov %rsp,out+32(%rip)\n mov %rbp,out+40(%rip)\n mov %rsi,out+48(%rip)\n mov %rdi,out+56(%rip)\n"
    " mov %r8,out+64(%rip)\n mov %r9,out+72(%rip)\n mov %r10,out+80(%rip)\n mov %r11,out+88(%rip)\n"
    " mov %r12,out+96(%rip)\n mov %r13,out+104(%rip)\n mov %r14,out+112(%rip)\n mov %r15,out+120(%rip)\n"
    ".irp n,0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15\n movdqa %xmm\\n,xout+16*\\n(%rip)\n.endr\n"
    " pushfq\n pop %rax\n shr $10,%rax\n and $1,%rax\n mov %rax,seen_df(%rip)\n cld\n"
    " mov saved_sp(%rip),%rsp\n pop %r15\n pop %r14\n pop %r13\n pop %r12\n pop %rbp\n pop %rbx\n ret");
void previous(void);
uint64_t seen_df;

#define CHECK(c) do { if (!(c)) { printf("line %d: %s\n", __LINE__, #c); exit(1); } } while (0)

static void run(int id, uint64_t result, int handled, uint64_t expect_calls) {
    *(uint32_t *)0xFEE00020 = (uint32_t)id << 24;
    answer = result; calls = panicked = 0; old_error = ~0ull;
    memset(out, 0, sizeof out); memset(xout, 0, sizeof xout);
    fault();
    in[4] = saved_sp;
    CHECK(!memcmp(in, out, sizeof in));
    CHECK(!memcmp(xin, xout, sizeof xin));
    CHECK(seen_df == 1);
    CHECK(calls == expect_calls);
    CHECK(panicked == !handled);
    if (!handled) CHECK(old_error == frame_error);
    if (calls) CHECK(seen_cr2 == cr2 && seen_error == frame_error && seen_align == 8);
}

int main(int argc, char **argv) {
    FILE *f = argc > 1 ? fopen(argv[1], "rb") : NULL;
    CHECK(f);
    code = mmap(NULL, 4096, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(code != MAP_FAILED);
    CHECK(fread(code, 1, 4096, f) == 117);
    CHECK(mmap((void *)0xFEE00000, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0) == (void *)0xFEE00000);
    uint64_t t = (uint64_t)table, p = (uint64_t)previous;
    memcpy(code + 52, &t, 8);
    memcpy(code + 109, &p, 8);
    entry = code;
    struct sigaction sa = { .sa_sigaction = on_segv, .sa_flags = SA_SIGINFO | SA_ONSTACK };
    stack_t alt = { .ss_sp = malloc(65536), .ss_size = 65536 };
    sigaltstack(&alt, NULL);
    sigaction(SIGSEGV, &sa, NULL);
    for (int i = 0; i < 16; i++) { in[i] = 0x1111111111111111ull * i + 0x77; memset(xin[i], 0x30 + i, 16); }
    table[0] = table[3] = table[255] = (uint64_t)handler;
    frame_error = 2;
    run(0, 1, 1, 1);
    run(3, 1, 1, 1);
    run(255, 1, 1, 1);
    frame_error = 3;
    run(3, 0, 0, 1); // the handler declines: the panic gate, frame intact
    run(4, 1, 0, 0); // a CPU without an entry
    puts("PASS: #PF stub bytes preserve all registers, retry handled faults and pass the rest on");
    return 0;
}
