/* Freestanding ring-3 client. Rebuild with bash user/build-hello.sh. */
#include "abi.h"

static void print(const char *s) {
    while (*s) um_putc((unsigned char)*s++);
}

static void require(int ok, const char *check) {
    if (ok) return;
    print("[user-exec] FAIL: ");
    print(check);
    print("\n");
    um_exit(1);
}

static void exercise_processes(void) {
    require(um_spawn(0, 0) == -UM_ENOENT, "unknown executable");
    require(um_wait(1) == -UM_ECHILD, "wait without a child");

    long child = um_spawn(UM_WORKER, 42);
    require(child > 0, "spawn");
    require(um_spawn(UM_WORKER, 1) == -UM_EBUSY, "one unreaped child");
    require(um_wait(child + 1) == -UM_ECHILD, "wait for unrelated PID");
    require(um_wait(child) == 42, "wait returns child exit status");
    require(um_wait(child) == -UM_ECHILD, "status consumed exactly once");

    // A new instance has fresh BSS even after the first dirtied its globals.
    child = um_spawn(UM_WORKER, 0);
    require(child > 0 && um_wait(child) == 0, "fresh child data and zero status");

    // This worker tries to read the parent's IPC VA, absent in the child.
    child = um_spawn(UM_WORKER, 256);
    require(child > 0 && um_wait(child) == UM_FAULT_BASE + 14,
            "parent IPC page is not inherited; wait reports #PF");
    require(*(volatile unsigned char *)UM_BOOT_IPC_VA == 'i', "parent survived");
    print("[user-exec] spawn, wait, isolated pages and fault status PASS\n");
}

void _start(void) {
    print("Hello from C in ring 3!\n");

    // This bootstrap client's IPC page is shared with the kernel only.
    volatile unsigned char *shared = (volatile unsigned char *)UM_BOOT_IPC_VA;
    print("[ipc] kernel sent: ");
    for (int i = 0; i < 128 && shared[i]; i++) {
        um_putc(shared[i]);
    }

    // Other direction: write a message into the ring-3 → kernel region of
    // the shared page, then ask the kernel to drain its bytes to serial.
    print("[ipc] ring 3 sends: ");
    const char *msg = "hi from ring 3 via shared page!\n";
    int i = 0;
    while (msg[i]) {
        shared[128 + i] = (unsigned char)msg[i];
        i++;
    }
    shared[128 + i] = 0;
    um_putc(0xFF); // Drain the bootstrap client's zero-terminated message.

    exercise_processes();

    um_yield();
    um_putc('A');
    um_yield();
    um_putc('B');
    um_yield();
    um_putc('C');
    um_putc('\n');

    // Stay runnable while measuring preemption (and throughout storm mode).
    // Once released by the latency observer, heartbeat without burning a slice.
    while (!shared[120]) __asm__ volatile("pause");
    for (;;) {
        um_call(0x61, 1000000, 0);
        um_putc('.');
    }
}
