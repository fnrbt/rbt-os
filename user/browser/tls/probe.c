/* Linux check: the harness passes an already-connected TCP socket as stdin.
 * Force short transport reads/writes even when all the data is buffered. */
#include "tls.h"
#include "../http/http.h"

static long call(long nr, long fd, long buf, long n) {
    __asm__ volatile("syscall" : "+a"(nr) : "D"(fd), "S"(buf), "d"(n)
                     : "rcx", "r11", "cc", "memory");
    return nr;
}

long web_read(long fd, void *buf, unsigned n) {
    return call(0, fd, (long)buf, n > 37 ? 37 : n);
}

long web_write(long fd, const void *buf, unsigned n) {
    return call(1, fd, (long)buf, n > 41 ? 41 : n);
}

static int transaction(void) {
    static const char request[] = "GET / HTTP/1.1\r\nHost: www.example.test\r\nConnection: close\r\n\r\n";
    int ret = tls_open(0, "www.example.test", web_read);
    if (ret < 0) return -ret;
    if (tls_write(0, request, sizeof request - 1) != sizeof request - 1) return 90;
    for (;;) {
        unsigned char buf[256];
        long n = tls_read(0, buf, sizeof buf);
        if (n < 0) return 91;
        if (!n) break;
        if (call(1, 1, (long)buf, n) != n) return 92;
    }
    tls_close(0);
    return 0;
}

__attribute__((force_align_arg_pointer, noreturn)) void _start(void) {
    call(60, transaction(), 0, 0);
    __builtin_unreachable();
}
