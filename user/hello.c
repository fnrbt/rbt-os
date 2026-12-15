/*
 * hello.c — tiny user-space test for the fsc OS ring-3 path.
 *
 * Build (run from repo root):
 *   bash user/build-hello.sh
 *
 * The OS exposes one syscall:
 *   rax = 0x55, rdi = byte → writes the low 8 bits of rdi to UART (COM1).
 * That's all we need to print a string.
 *
 * Linked statically at user VA 0x80_0000_0000 (matches usermode.fs).
 */

static inline long do_syscall(long a, long d) {
    register long rax __asm__("rax") = a;
    register long rdi __asm__("rdi") = d;
    // OS syscall stub clobbers r10 (scratch) and rdx (UART port). See
    // memory/syscall-stub-clobbers.md.
    __asm__ volatile("syscall"
                     : "+r"(rax)
                     : "r"(rdi)
                     : "rcx", "r11", "r10", "rdx", "memory");
    return rax;
}

static inline long syscall_putc(unsigned char c) {
    return do_syscall(0x55, (long)c);
}

// Trigger the kernel's "drain shared page" path — see umBuildSyscallStub.
// Reads zero-terminated bytes from the kernel's DrainBase slot (=ipc shared
// page + 128) and OUTs each to UART.
static inline void syscall_drain(void) {
    do_syscall(0x55, 0xFF);
}

// Yield: return control to the kernel scheduler. Does not return (yet) — the
// kernel halts after handling for now. Later, kernel will dispatch other
// procs and eventually re-enter us.
static inline void syscall_yield(void) {
    do_syscall(0x60, 0);
}

static void print(const char *s) {
    while (*s) syscall_putc((unsigned char)*s++);
}

void _start(void) {
    print("Hello from C in ring 3!\n");

    // Read kernel-supplied bytes from the IPC shared page (mapped at
    // umIpcSharedVa in os/usermode.fs, U/S=1). Proves that ring 3 can touch
    // a page the kernel populated and aliased into our user half — the
    // foundation for ring-IPC.
    volatile unsigned char *shared = (volatile unsigned char *)0x8000010000UL;
    print("[ipc] kernel sent: ");
    for (int i = 0; i < 128 && shared[i]; i++) {
        syscall_putc(shared[i]);
    }

    // Other direction: write a message into the ring-3 → kernel region of
    // the shared page, then ask the kernel to drain it. The kernel reads from
    // its DrainBase slot (= shared + 128) and OUTs each byte.
    print("[ipc] ring 3 sends: ");
    const char *msg = "hi from ring 3 via shared page!\n";
    int i = 0;
    while (msg[i]) {
        shared[128 + i] = (unsigned char)msg[i];
        i++;
    }
    shared[128 + i] = 0;
    syscall_drain();

    syscall_yield();
    syscall_putc('A');
    syscall_yield();
    syscall_putc('B');
    syscall_yield();
    syscall_putc('C');
    syscall_putc('\n');

    // Idle loop that prints '.' periodically — proves ring 3 keeps running
    // even while the LAPIC timer ISR preempts it (we should see '.' and 'T'
    // interleaved).
    unsigned long spin = 0;
    for (;;) {
        spin++;
        if ((spin & 0x3FFFFFF) == 0) syscall_putc('.');
        __asm__ volatile("pause");
    }
}
