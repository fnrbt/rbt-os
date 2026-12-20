/* Freestanding HTTP/1.1 GET. One connection per hop: no ambient credentials,
 * proxy, connection pool or speculative read past the framed message. */
#include "http.h"
#include "../tls/tls.h"

static void copy(void *dst, const void *src, unsigned n) {
    unsigned char *d = dst;
    const unsigned char *s = src;
    while (n--) *d++ = *s++;
}
static int equal(const char *s, const char *t, unsigned n) {
    while (n--) if (*s++ != *t++) return 0;
    return 1;
}
static const char *until(const char *s, char c) {
    while (*s && *s != c) s++;
    return s;
}
static unsigned length(const char *s) { return until(s,0)-s; }
static void copy_string(char *d, const char *s) { while ((*d++ = *s++)) {} }
static char lower(char c) { return c >= 'A' && c <= 'Z' ? c+32 : c; }
static int digit(char c) { return c >= '0' && c <= '9'; }
static int hex(char c) {
    if (digit(c)) return c-'0';
    c = lower(c);
    return c >= 'a' && c <= 'f' ? c-'a'+10 : -1;
}
static int token(char c) {
    return digit(c) || (lower(c) >= 'a' && lower(c) <= 'z') || *until("!#$%&'*+-.^_`|~",c);
}
static int same(const char *s, const char *t) {
    while (*s && *s == *t) { s++; t++; }
    return *s == *t;
}
static int starts(const char *s, const char *prefix) {
    while (*prefix) if (lower(*s++) != *prefix++) return 0;
    return 1;
}
static int is(const char *s, const char *t) {
    while (*s && lower(*s) == lower(*t)) { s++; t++; }
    return !*s && !*t;
}
static char *trim(char *s) {
    while (*s == ' ' || *s == '\t') s++;
    char *p = s+length(s);
    while (p > s && (p[-1] == ' ' || p[-1] == '\t')) *--p = 0;
    return s;
}
static char *split(char *s, char c) {
    while (*s && *s != c) s++;
    if (!*s) return 0;
    *s = 0;
    return s+1;
}
static long decimal(const char *s, const char *end) {
    if (s == end) return -1;
    long n = 0;
    while (s < end) {
        if (!digit(*s) || n > (__LONG_MAX__-(*s-'0'))/10) return -1;
        n = n*10+(*s++-'0');
    }
    return n;
}
struct buffer { char *data; unsigned n, cap; };
static int add(struct buffer *b, const char *s, unsigned n) {
    if (n >= b->cap-b->n) return 0;
    copy(b->data+b->n,s,n);
    b->n += n;
    b->data[b->n] = 0;
    return 1;
}
static int put(struct buffer *b, const char *s) { return add(b,s,length(s)); }

#include "url.h"
#include "store.h"

enum coding { IDENTITY, GZIP, DEFLATE, UNKNOWN };
struct headers {
    long length;
    int chunked, encoded, restricted, revalidated;
    enum coding coding;
    char location[HTTP_URL_MAX], allowed[272];
    struct cache_control cc;
    char cookies[16384];
    unsigned cookies_size;
};

/* Cookies and the foreground cache belong to the document. Parsing state
 * and the sliding decompression window belong to one HTTP transaction. */
struct transaction {
    struct http_job *job;
    unsigned char history[32768];
    struct http_response *response;
    http_sink sink;
    void *context;
    unsigned limit;
    int fd, secure;
    unsigned char input[16384];
    unsigned pos, end;
    char request[16384], line[8192], next[HTTP_URL_MAX];
    struct headers h;
    long remaining;
    int need_crlf, done;
};
static struct transaction foreground, *current=&foreground;
#define tx (*current)

/* Preserve the ordinary call stack of the HTTP parser, inflater and TLS
 * engine when the socket would block. No threads or second protocol path.
 * A yield is a SysV call: only the callee-saved registers survive it. */
struct http_job {
    struct transaction io;
    _Alignas(16) unsigned long stack[16384];
    void *worker, *caller;
    char origin[HTTP_URL_MAX], url[HTTP_URL_MAX];
    unsigned flags, limit;
    int result, cancelled;
    unsigned char *dst;
    unsigned capacity, written, reads;
    long idle_since;
};
static struct http_job jobs[HTTP_DOWNLOADS];

__attribute__((naked,noinline))
static void switch_stack(void **save __attribute__((unused)), void *next __attribute__((unused))) {
    __asm__ volatile(
        "push %rbp; push %rbx; push %r12; push %r13; push %r14; push %r15;"
        "mov %rsp,(%rdi); mov %rsi,%rsp;"
        "pop %r15; pop %r14; pop %r13; pop %r12; pop %rbx; pop %rbp; ret");
}

static int suspend(struct http_job *j) {
    switch_stack(&j->worker,j->caller);
    return j->cancelled || web_cancelled();
}

static long transport_read(long fd,void *buf,unsigned n) {
    struct http_job *j=tx.job;
    if (!j) return web_read(fd,buf,n);
    for (;;) {
        if (!j->reads && suspend(j)) return -1;
        j->reads--;
        long got=web_try_read(fd,buf,n);
        if (got!=-11) {
            j->idle_since=0;
            return got;
        }
        long now=web_time();
        if (!j->idle_since) j->idle_since=now;
        if (now-j->idle_since>=30000 || suspend(j)) return -1;
    }
}

static int deliver(const void *p, unsigned n) {
    struct http_response *r = tx.response;
    if (n > tx.limit-r->size) return HTTP_TOO_LARGE;
    if (web_cancelled() || tx.sink(tx.context,r,p,n)) return HTTP_CANCELLED;
    r->size += n;
    return 0;
}

static int transmit(unsigned n) {
    unsigned sent = 0;
    while (sent < n) {
        if (web_cancelled()) return HTTP_CANCELLED;
        const char *p = tx.request+sent;
        long k = tx.secure ? tls_write(tx.fd,p,n-sent) : web_write(tx.fd,p,n-sent);
        if (k <= 0) return web_cancelled() ? HTTP_CANCELLED : HTTP_NETWORK;
        sent += k;
    }
    return 0;
}

static int refill(void) {
    if (web_cancelled()) return HTTP_CANCELLED;
    long n = tx.secure ? tls_read(tx.fd,tx.input,sizeof tx.input) : transport_read(tx.fd,tx.input,sizeof tx.input);
    if (n < 0) return web_cancelled() ? HTTP_CANCELLED : HTTP_NETWORK;
    tx.pos = 0;
    tx.end = n;
    return n;
}

/* Lines are strict CRLF. Reject control characters and obsolete folding. */
static int line(void) {
    unsigned n = 0;
    int cr = 0;
    for (;;) {
        if (tx.pos == tx.end) {
            int k = refill();
            if (k <= 0) return k ? k : HTTP_PROTOCOL;
        }
        unsigned c = tx.input[tx.pos++];
        if (cr) {
            if (c != '\n') return HTTP_PROTOCOL;
            tx.line[n] = 0;
            return n;
        }
        if (c == '\r') cr = 1;
        else {
            if ((c < 32 && c != '\t') || c == 127) return HTTP_PROTOCOL;
            if (n == sizeof tx.line-1) return HTTP_TOO_LARGE;
            tx.line[n++] = c;
        }
    }
}

static char *field(void) {
    char *s = tx.line;
    while (token(*s)) s++;
    if (s == tx.line || *s != ':') return 0;
    *s++ = 0;
    return trim(s);
}

static int header(struct headers *h, char *name, char *v) {
    unsigned n = length(v);
    struct cache_control *cc = &h->cc;
    if (is(name,"content-length")) {
        if (h->length >= 0 || h->chunked || (h->length = decimal(v,v+n)) < 0) return 0;
    } else if (is(name,"transfer-encoding")) {
        if (h->length >= 0 || h->chunked || !is(v,"chunked")) return 0;
        h->chunked = 1;
    } else if (is(name,"content-encoding")) {
        if (h->encoded) return 0;
        h->encoded = 1;
        h->coding = is(v,"gzip") || is(v,"x-gzip") ? GZIP : is(v,"deflate") ? DEFLATE :
                    is(v,"identity") ? IDENTITY : UNKNOWN;
    } else if (is(name,"content-type")) {
        if (tx.response->type[0]) return 0;
        if (n >= sizeof tx.response->type) v[sizeof tx.response->type-1] = 0;
        copy_string(tx.response->type,v);
    } else if (is(name,"location")) {
        if (h->location[0] || n >= sizeof h->location) return 0;
        copy_string(h->location,v);
    } else if (is(name,"access-control-allow-origin")) {
        if (h->allowed[0] || !n || n >= sizeof h->allowed) return 0;
        copy_string(h->allowed,v);
    } else if (is(name,"cross-origin-resource-policy")) {
        if (is(v,"same-origin") || is(v,"same-site")) h->restricted = 1;
    } else if (is(name,"set-cookie")) {
        cc->no_store = 1;
        if (n <= 4096 && n+1 <= sizeof h->cookies-h->cookies_size) {
            copy_string(h->cookies+h->cookies_size,v);
            h->cookies_size += n+1;
        }
    } else if (is(name,"cache-control")) directives(cc,v);
    else if (is(name,"pragma") && is(v,"no-cache")) cc->no_cache = 1;
    else if (is(name,"vary") && !is(v,"accept-encoding") && !is(v,"origin")) cc->no_store = 1;
    else if (is(name,"etag") && n < sizeof cc->etag) copy_string(cc->etag,v);
    else if (is(name,"last-modified") && n < sizeof cc->modified) copy_string(cc->modified,v);
    else if (is(name,"expires")) cc->expires = http_date(v);
    else if (is(name,"date")) cc->date = http_date(v);
    else if (is(name,"age")) {
        cc->age = decimal(v,v+n);
        if (cc->age < 0 || cc->age > 2147483647L) cc->no_store = 1;
    }
    return 1;
}

static int read_headers(void) {
    struct headers *h = &tx.h;
    unsigned total = 0;
    int status;
    do {
        int n = line();
        if (n < 0) return n;
        total += n+2;
        char *s = tx.line;
        if (n < 12 || (!starts(s,"http/1.1 ") && !starts(s,"http/1.0 ")) ||
            (n > 12 && s[12] != ' ')) return HTTP_PROTOCOL;
        status = decimal(s+9,s+12);
        if (status < 100 || status > 599 || status == 101) return HTTP_PROTOCOL;
        h->length = -1;
        h->chunked = h->encoded = h->restricted = h->revalidated = h->cookies_size = 0;
        h->coding = IDENTITY;
        h->location[0] = h->allowed[0] = tx.response->type[0] = 0;
        h->cc.etag[0] = h->cc.modified[0] = 0;
        h->cc.max_age = h->cc.date = h->cc.expires = -1;
        h->cc.no_store = h->cc.no_cache = h->cc.explicit_control = h->cc.age = 0;
        for (;;) {
            n = line();
            if (n < 0) return n;
            total += n+2;
            if (total > 65536) return HTTP_TOO_LARGE;
            if (!n) break;
            char *v = field();
            if (!v || !header(h,tx.line,v)) return HTTP_PROTOCOL;
        }
    } while (status < 200);
    tx.response->status = status;
    tx.remaining = h->chunked ? 0 : h->length;
    tx.need_crlf = tx.done = 0;
    return 0;
}

static int chunk(void) {
    if (tx.need_crlf) {
        int n = line();
        if (n) return n < 0 ? n : HTTP_PROTOCOL;
    }
    int n = line();
    if (n < 0) return n;
    const char *s = tx.line;
    int v = hex(*s);
    if (v < 0) return HTTP_PROTOCOL;
    do {
        if (tx.remaining > (__LONG_MAX__-v)/16) return HTTP_PROTOCOL;
        tx.remaining = tx.remaining*16+v;
        v = hex(*++s);
    } while (v >= 0);
    while (*s == ' ' || *s == '\t') s++;
    if (*s && *s != ';') return HTTP_PROTOCOL;
    tx.need_crlf = 1;
    if (tx.remaining) return 0;
    unsigned total = 0;
    for (;;) {
        n = line();
        if (n < 0) return n;
        if (!n) break;
        total += n+2;
        if (total > 65536 || !field() || is(tx.line,"content-length") || is(tx.line,"transfer-encoding"))
            return HTTP_PROTOCOL;
    }
    tx.done = 1;
    return 0;
}

/* The caller borrows a contiguous run of entity bytes until the next call.
 * End of a chunk or transport read is not end of a compressed stream. */
static int payload(const unsigned char **p) {
    if (tx.done) return 0;
    if (tx.remaining == 0) {
        if (!tx.h.chunked) return 0;
        int err = chunk();
        if (err || tx.done) return err;
    }
    if (tx.pos == tx.end) {
        int k = refill();
        if (k < 0) return k;
        if (!k) return tx.remaining < 0 ? 0 : HTTP_PROTOCOL;
    }
    unsigned n = tx.end-tx.pos;
    if (tx.remaining >= 0) {
        if (tx.remaining < n) n = tx.remaining;
        tx.remaining -= n;
    }
    *p = tx.input+tx.pos;
    tx.pos += n;
    return n;
}

#include "inflate.h"

static int read_body(void) {
    struct http_response *r = tx.response;
    int empty = r->status == 204 || r->status == 205 || r->status == 304;
    if (!empty && tx.h.coding == UNKNOWN) return HTTP_ENCODING;
    r->length = empty ? 0 : tx.h.coding == IDENTITY ? tx.h.length : -1;
    if (r->length > tx.limit) return HTTP_TOO_LARGE;
    int err = deliver(0,0);
    if (err || empty) return err;
    if (tx.h.coding != IDENTITY) return decompress(tx.h.coding);
    for (;;) {
        const unsigned char *p;
        int n = payload(&p);
        if (n <= 0) return n;
        err = deliver(p,n);
        if (err) return err;
    }
}

static int from_cache(const struct cache_entry *e) {
    if (e->n > tx.limit) return HTTP_TOO_LARGE;
    tx.response->status = 200;
    tx.response->length = e->n;
    copy_string(tx.response->type,e->type);
    int err = deliver(0,0);
    if (err || !e->n) return err;
    return deliver(e->data,e->n);
}

static int redirect_status(int s) {
    return s == 300 || s == 301 || s == 302 || s == 303 || s == 307 || s == 308;
}

static int receive(const struct authority *a, const char *target, unsigned flags,
                   const char *origin, int anonymous, struct cache_entry *entry) {
    int err = read_headers();
    if (err) return err;
    struct headers *h = &tx.h;
    struct http_response *r = tx.response;
    if (anonymous) {
        if ((flags == HTTP_EMBED && h->restricted) ||
            (flags == HTTP_CORS && !same(h->allowed,"*") && !same(h->allowed,origin))) return HTTP_DENIED;
    } else {
        for (unsigned i=0; i<h->cookies_size;) {
            char *s = h->cookies+i;
            i += length(s)+1;
            set_cookie(a,target,s,web_time()/1000,0);
        }
    }
    if (redirect_status(r->status) && h->location[0]) {
        err = resolve(r->url,h->location,tx.next,1);
        if (err) return err;
        return 1;
    }
    if (r->status == 304 && entry && (entry->etag[0] || entry->modified[0])) {
        if (entry->etag[0] && h->cc.etag[0] && !same(entry->etag,h->cc.etag)) return HTTP_PROTOCOL;
        update_cache(entry,&h->cc,web_time()/1000,1);
        h->revalidated = 1;
        return from_cache(entry);
    }
    return read_body();
}

static int collect(void *context, const struct http_response *r, const void *p, unsigned n) {
    if (n) copy((unsigned char *)context+r->size,p,n);
    return 0;
}

static int fetch(const char *url, const char *origin, unsigned flags) {
    struct http_response *r = tx.response;
    struct authority a, client;
    if (flags > HTTP_CORS || (!origin && flags != HTTP_NAVIGATE)) return HTTP_DENIED;
    /* A caller may reuse the previous response's URL as its initiator. Keep
     * that security principal before resolution replaces the output URL. */
    if (origin && !authority(origin,&client)) return HTTP_BAD_URL;
    int err = http_resolve(origin,url,r->url);
    if (err) return err;
    if (!origin && !authority(r->url,&client)) return HTTP_BAD_URL;
    int secure = client.secure, cross = 0, tainted = 0;
    char previous[272];
    for (unsigned hop=0; hop<=20; hop++) {
        if (web_cancelled()) return HTTP_CANCELLED;
        const char *target = authority(r->url,&a);
        if (!target) return HTTP_BAD_URL;
        if (secure && !a.secure) return HTTP_DENIED;
        secure = a.secure;
        if (cross && !same(previous,a.origin)) tainted = 1;
        if (!same(client.origin,a.origin)) cross = 1;
        if (cross && flags == HTTP_SAME_ORIGIN) return HTTP_DENIED;
        int anonymous = cross && flags != HTTP_NAVIGATE;
        const char *request_origin = tainted ? "null" : client.origin;
        struct buffer b = {tx.request,0,sizeof tx.request};
        put(&b,"GET ");
        add(&b,target,until(target,'#')-target);
        put(&b," HTTP/1.1\r\nHost: ");
        put(&b,a.origin+(secure ? 8 : 7));
        put(&b,"\r\nUser-Agent: rbt-browser/1.0\r\nAccept: */*\r\nAccept-Encoding: gzip, deflate\r\nConnection: close\r\n");
        if (anonymous && flags == HTTP_CORS) {
            put(&b,"Origin: ");
            put(&b,request_origin);
            put(&b,"\r\n");
        }
        long now = web_time()/1000;
        int credentials = anonymous ? 0 : send_cookies(&b,a.origin,target,now,cross,0);
        if (credentials < 0) return HTTP_TOO_LARGE;
        unsigned mode = flags | (unsigned)cross<<2 | (unsigned)tainted<<3;
        /* A suspended transfer must not borrow a slot evictable by another request. */
        struct cache_entry *entry = credentials || tx.job ? 0 : lookup_cache(r->url,client.origin,mode);
        if (entry) {
            if (!entry->no_cache && now >= entry->stored && now-entry->stored < entry->lifetime)
                return from_cache(entry);
            if (entry->etag[0]) {
                put(&b,"If-None-Match: ");
                put(&b,entry->etag);
                put(&b,"\r\n");
            } else if (entry->modified[0]) {
                put(&b,"If-Modified-Since: ");
                put(&b,entry->modified);
                put(&b,"\r\n");
            }
        }
        if (!put(&b,"\r\n")) return HTTP_TOO_LARGE;
        long fd = web_open(a.host,a.port);
        if (fd < 0) return web_cancelled() ? HTTP_CANCELLED : HTTP_NETWORK;
        if (fd > __INT_MAX__) { web_close(fd); return HTTP_NETWORK; }
        tx.fd = fd;
        tx.secure = secure;
        tx.pos = tx.end = 0;
        if (secure && tls_open(tx.fd,a.host,transport_read) != 0) {
            web_close(fd);
            return web_cancelled() ? HTTP_CANCELLED : HTTP_TLS;
        }
        err = transmit(b.n);
        if (!err) err = receive(&a,target,flags,request_origin,anonymous,entry);
        if (secure) tls_close(tx.fd);
        web_close(fd);
        if (web_cancelled()) return HTTP_CANCELLED;
        if (err < 0) return err;
        if (!err) {
            if (!credentials && tx.sink == collect && !tx.h.revalidated)
                save_cache(entry,&tx.h.cc,now,r,client.origin,mode,tx.context);
            return 0;
        }
        copy_string(previous,a.origin);
        copy_string(r->url,tx.next);
    }
    return HTTP_REDIRECTS;
}

int http_stream(const char *url, const char *origin, unsigned flags, unsigned limit,
                struct http_response *response, http_sink sink, void *context) {
    tx.response = response;
    tx.sink = sink;
    tx.context = context;
    tx.limit = limit;
    response->status = response->size = 0;
    response->length = -1;
    response->type[0] = 0;
    int err = fetch(url,origin,flags);
    if (err) response->status = response->size = 0;
    return err;
}

int http_get(const char *url, const char *origin, unsigned flags,
             void *body, unsigned capacity, struct http_response *response) {
    return http_stream(url,origin,flags,capacity,response,collect,body);
}

static int download_sink(void *context,const struct http_response *r,const void *data,unsigned n) {
    struct http_job *j=context;
    if (r->status<200 || r->status>=300) return 1;
    const unsigned char *p=data;
    while (n) {
        unsigned take=j->capacity-j->written;
        if (take>n) take=n;
        copy(j->dst+j->written,p,take);
        j->written+=take;
        p+=take;
        n-=take;
        if (j->written==j->capacity && suspend(j)) return 1;
    }
    return 0;
}

static void download_run(void) {
    struct http_job *j=tx.job;
    struct http_response response;
    j->result=http_stream(j->url,j->origin,j->flags,j->limit,&response,download_sink,j);
    switch_stack(&j->worker,j->caller);
    __builtin_unreachable();
}

struct http_job *http_download(const char *url,const char *origin,unsigned flags,unsigned limit) {
    if (!origin || !*origin || length(origin)>=HTTP_URL_MAX || length(url)>=HTTP_URL_MAX) return 0;
    for (unsigned i=0;i<HTTP_DOWNLOADS;i++) {
        struct http_job *j=jobs+i;
        if (j->origin[0]) continue;
        j->io.job=j;
        copy_string(j->origin,origin);
        copy_string(j->url,url);
        j->flags=flags;
        j->limit=limit;
        j->cancelled=0;
        j->idle_since=0;
        j->worker=0;
        return j;
    }
    return 0;
}

static int resume(struct http_job *j) {
    j->result=1;
    j->reads=32;
    current=&j->io;
    switch_stack(&j->caller,j->worker);
    current=&foreground;
    if (j->result!=1) j->origin[0]=0;
    return j->result;
}

int http_next(struct http_job *j,void *dst,unsigned capacity,unsigned *written) {
    if (!j->worker) {
        /* Six saved registers, a return address and the ABI's 8-byte
         * entry alignment. The trampoline always yields back, never returns. */
        unsigned long *top=j->stack+sizeof j->stack/sizeof *j->stack;
        top[-2]=(unsigned long)download_run;
        j->worker=top-8;
    }
    j->dst=dst;
    j->capacity=capacity;
    j->written=0;
    int result=resume(j);
    *written=result<0 ? 0 : j->written;
    return result;
}

void http_cancel(struct http_job *j) {
    /* Unwind through the normal TLS/HTTP close path, even mid-handshake. */
    if (!j->worker) j->origin[0]=0;
    else {
        j->cancelled=1;
        resume(j);
    }
}
