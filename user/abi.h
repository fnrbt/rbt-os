#ifndef FSC_USER_ABI_H
#define FSC_USER_ABI_H

#define UM_BOOT_IPC_VA 0x8000010000UL

enum {
    UM_WORKER = 1,  /* bundled ELF; its initial argument arrives in RDI */
    UM_FAULT_BASE = 256,
    UM_EPERM = 1,
    UM_ENOENT = 2,
    UM_ECHILD = 10,
    UM_EAGAIN = 11,
    UM_EBUSY = 16,
};

/* x86-64 ring-3 ABI: number/result in RAX; arguments in RDI and RSI. */
static inline long um_call(long number, long first, long second) {
    __asm__ volatile("syscall"
                     : "+a"(number)
                     : "D"(first), "S"(second)
                     : "rcx", "r11", "memory");
    return number;
}

static inline void um_putc(unsigned char c) { um_call(0x55, c, 0); }
static inline void um_yield(void) { um_call(0x60, 0, 0); }

static inline _Noreturn void um_exit(unsigned char status) {
    um_call(0x62, status, 0);
    __builtin_trap();
}

/* Return a positive PID or a negative error. Only the bootstrap client may
 * launch programs, and it may have at most one unreaped child. */
static inline long um_spawn(long executable, long argument) {
    return um_call(0x63, executable, argument);
}

/* Wait for this caller's child, consuming its result once. A normal exit
 * returns 0..255; a fault returns UM_FAULT_BASE + the x86 exception vector. */
static inline long um_wait(long pid) { return um_call(0x64, pid, 0); }

#endif
