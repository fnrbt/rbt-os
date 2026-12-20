/* Linux socket adapter for check.py. As in the VM, no libc or allocator.
 * Only loopback is reachable; vary the logical DNS name for origin and TLS. */
#include "http.h"

static long call(long nr, long a, long b, long c) {
    __asm__ volatile("syscall" : "+a"(nr) : "D"(a), "S"(b), "d"(c)
                     : "rcx", "r11", "cc", "memory");
    return nr;
}

long web_open(const char *host, unsigned port) {
    if (!*host) return -1;
    unsigned char addr[16] = {2,0,port>>8,port,127,0,0,1};
    long fd = call(41,2,1,0);
    if (fd >= 0 && call(42,fd,(long)addr,sizeof addr)) { web_close(fd); return -1; }
    return fd;
}
long web_open_tls(const char *host, unsigned port) {
    unsigned hlen = 0;
    while (host[hlen]) hlen++;
    if (!hlen || hlen > 253) return -1;
    unsigned char addr[16] = {2,0,TLS_SHIM_PORT>>8,TLS_SHIM_PORT&255,127,0,0,1};
    long fd = call(41,2,1,0);
    if (fd < 0) return -1;
    if (call(42,fd,(long)addr,sizeof addr)) { web_close(fd); return -1; }
    unsigned char hdr[3] = {port>>8, port&255, hlen};
    if (call(1,fd,(long)hdr,3) != 3 || call(1,fd,(long)host,hlen) != (long)hlen) { web_close(fd); return -1; }
    unsigned char ok = 0;
    if (call(0,fd,(long)&ok,1) != 1 || ok != 1) { web_close(fd); return -2; }
    return fd;
}
void web_close(long fd) { call(3,fd,0,0); }
long web_read(long fd, void *buf, unsigned n) { return call(0,fd,(long)buf,n > 37 ? 37 : n); }
long web_try_read(long fd, void *buf, unsigned n) {
    struct { int fd; short events,revents; } p = {fd,1,0};
    long ready = call(7,(long)&p,1,0);
    return ready > 0 ? web_read(fd,buf,n) : ready < 0 ? ready : -11;
}
long web_write(long fd, const void *buf, unsigned n) { return call(1,fd,(long)buf,n > 23 ? 23 : n); }
long web_time(void) {
    long ts[2];
    return call(228,0,(long)ts,0) ? 0 : ts[0]*1000+ts[1]/1000000;
}
static int cancelled;
int web_cancelled(void) { return cancelled; }

static int transfer(int write, void *buf, unsigned n) {
    while (n) {
        long k = call(write,write,(long)buf,n);
        if (k <= 0) return 0;
        n -= k;
        buf = (char *)buf+k;
    }
    return 1;
}

static char input[512*1024], other[8192], output[512*1024];
static struct http_response response;
static int headers;
static int stream(void *cancel, const struct http_response *r, const void *data, unsigned n) {
    if (!data) {
        if (headers || !r->status || !r->type[0] || !r->url[0] || r->size || n) return 1;
        headers = 1;
    } else {
        if (!headers || !n || n > sizeof output-r->size) return 1;
        for (unsigned i=0; i<n; i++) output[r->size+i] = ((const char *)data)[i];
        if (cancel) cancelled = 1;
    }
    return 0;
}

static int run(void) {
    struct http_job *jobs[HTTP_DOWNLOADS] = {0};
    struct { unsigned op, flags, limit, n, m; } cmd;
    while (transfer(0,&cmd,sizeof cmd)) {
        if (cmd.n >= sizeof input || cmd.m >= sizeof other || cmd.limit > sizeof output ||
            !transfer(0,input,cmd.n) || !transfer(0,other,cmd.m)) return 1;
        input[cmd.n] = other[cmd.m] = 0;
        headers = cancelled = 0;
        response.size = 0;
        const char *origin = cmd.m ? other : 0;
        if (cmd.op < 3 && cmd.m && cmd.m < sizeof response.url) {
            for (unsigned i=0; i<=cmd.m; i++) response.url[i] = other[i];
            origin = response.url;
        }
        int err;
        switch (cmd.op) {
        case 0: err = http_get(input,origin,cmd.flags,output,cmd.limit,&response); break;
        case 1:
        case 2: err = http_stream(input,origin,cmd.flags,cmd.limit,&response,stream,cmd.op == 2 ? &cmd : 0); break;
        case 3: err = http_resolve(origin,input,response.url); break;
        case 4: err = http_cookie_set(input,other); break;
        case 5: err = http_cookie_get(input,output,cmd.limit); break;
        case 6: err = http_inflate(input,cmd.n,output,cmd.limit); break;
        case 7: http_reset(); err = 0; break;
        case 8:
            if (cmd.flags >= HTTP_DOWNLOADS || jobs[cmd.flags]) return 4;
            jobs[cmd.flags] = http_download(input,other,HTTP_EMBED,cmd.limit);
            err = jobs[cmd.flags] ? 0 : HTTP_BAD_URL;
            break;
        case 9:
            if (cmd.flags >= HTTP_DOWNLOADS || !jobs[cmd.flags]) return 5;
            err = http_next(jobs[cmd.flags],output,cmd.limit,&response.size);
            if (err <= 0) jobs[cmd.flags] = 0;
            response.status = err;
            if (err > 0) err = 0;
            break;
        default: return 2;
        }
        if (err >= 0 && (cmd.op == 5 || cmd.op == 6)) { response.size = err; err = 0; }
        if (!transfer(1,&err,sizeof err) || !transfer(1,&response,sizeof response) ||
            !transfer(1,output,response.size)) return 3;
    }
    return 0;
}

__attribute__((force_align_arg_pointer,noreturn)) void _start(void) {
    call(60,run(),0,0);
    __builtin_unreachable();
}
