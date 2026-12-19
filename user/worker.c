#include "abi.h"

static volatile unsigned long visits;

_Noreturn void _start(unsigned long argument) {
    if (visits != 0 || um_spawn(UM_WORKER, 0) != -UM_EPERM) um_exit(125);
    visits = argument + 1;
    um_yield();
    if (visits != argument + 1) um_exit(125);

    if (argument == 256) {
        // The launcher has this mapping, but this process must not inherit it.
        (void)*(volatile unsigned char *)UM_BOOT_IPC_VA;
        um_exit(125);
    }
    um_exit(argument <= 255 ? (unsigned char)argument : 125);
}
