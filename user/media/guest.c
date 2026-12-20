// SysV x86-64 entry. The same freestanding ELF can be run directly under
// Linux: fd 3 is the shared object, stdin/stdout carry one credit at a time.
#include "rbt_media.h"

static long call(long nr, long a, long b, long c) {
    __asm__ volatile("syscall" : "+a"(nr) : "D"(a), "S"(b), "d"(c)
                     : "rcx", "r11", "cc", "memory");
    return nr;
}

static long map(long size) {
    register long flags __asm__("r10") = 1; // MAP_SHARED
    register long fd __asm__("r8") = 3;
    register long offset __asm__("r9") = 0;
    long nr = 9;
    __asm__ volatile("syscall" : "+a"(nr) : "D"(0L), "S"(size), "d"(3L),
                     "r"(flags), "r"(fd), "r"(offset)
                     : "rcx", "r11", "cc", "memory");
    return nr;
}

__attribute__((noreturn)) static void quit(long status) {
    call(60, status, 0, 0);
    __builtin_unreachable();
}

static unsigned char token;

static void receive(void) {
    unsigned char byte;
    long n = call(0, 0, (long)&byte, 1);
    if (!n) quit(0);
    if (n != 1) quit(2);
    token = byte;
}

// Suspend inside AVIO when the demuxer needs another chunk. The decoder
// retains its stack; the host resumes this same request with more input.
static int exchange(void) {
    unsigned char byte = token;
    if (call(1, 1, (long)&byte, 1) != 1) quit(2);
    receive();
    return 0;
}

__attribute__((force_align_arg_pointer, noreturn)) void _start(void) {
    _Static_assert(RBT_MEDIA_OUTPUT_OFFSET == 4096, "shared input page alignment");
    const long size = call(8, 3, 0, 2); // lseek(fd, 0, SEEK_END)
    if (size <= RBT_MEDIA_INPUT_OFFSET || size > RBT_MEDIA_INPUT_OFFSET + RBT_MEDIA_INPUT_MAX)
        quit(1);
    const long mapping = map(size);
    if (mapping < 0 || call(10, mapping + RBT_MEDIA_INPUT_OFFSET,
                            size - RBT_MEDIA_INPUT_OFFSET, 1) != 0) // PROT_READ
        quit(1);
    receive();
    for (;;) {
        rbt_media_step_stream((void *)mapping, (size_t)size, exchange);
        exchange();
    }
}
