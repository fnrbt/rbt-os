#define _GNU_SOURCE
#include "binding.h"
#include <assert.h>
#include <errno.h>
#include <stddef.h>
#include <stdlib.h>
#include <sys/socket.h>

/* Unlinked entries stay unavailable; never synthesize an NT success. */
#define SVC_(name, n) extern void Nt##name(void) __attribute__((weak));
#include <sysfuncs.h>
#include <w32ksvc64.h>
#undef SVC_
#define SVC_(name, n) {n, Nt##name},
static const struct service native[] = {
#include <sysfuncs.h>
};
static const struct service gui[] = {
#include <w32ksvc64.h>
};
#undef SVC_

struct endpoint local_endpoint(void)
{
    return (struct endpoint){-1, native, gui};
}

static const struct service *lookup(const struct endpoint *e, uint64_t id)
{
    if (id < nt_end) return e->nt + id;
    if (e->gui && id >= 0x1000 && id < gui_end) return e->gui + (id - 0x1000);
    return NULL;
}

struct frame {
    uint64_t id;
    uint64_t args[capacity];
};

static size_t bytes(unsigned count)
{
    return offsetof(struct frame, args) + count * sizeof(uint64_t);
}

/* The host fixture supplies the fault boundary, not syscall implementations. */
extern uint64_t invoke(entry target, const uint64_t *words, unsigned count);

static uint64_t dispatch(const struct endpoint *e, const struct frame *f, size_t size)
{
    const struct service *s = size >= bytes(0) ? lookup(e, f->id) : NULL;
    if (!s || !s->target || size != bytes(s->count)) return 0xc000001c; /* invalid service */
    return invoke(s->target, f->args, s->count);
}

/* SOCK_SEQPACKET is the Linux experiment's domain crossing. Only the register
 * and stack words cross; pointees retain their addresses in the caller view. */
static ssize_t receive(int fd, void *buf, size_t len)
{
    ssize_t n;
    do n = recv(fd, buf, len, MSG_TRUNC); while (n < 0 && errno == EINTR);
    return n;
}

static void send_record(int fd, const void *buf, size_t len)
{
    ssize_t n;
    do n = send(fd, buf, len, MSG_NOSIGNAL); while (n < 0 && errno == EINTR);
    if (n != (ssize_t)len) abort();
}

void serve(int fd, const struct endpoint *executive)
{
    for (;;) {
        struct frame f;
        ssize_t n = receive(fd, &f, sizeof(f));
        if (n < 0) abort();
        if (!n) return;
        uint64_t result = dispatch(executive, &f, n);
        send_record(fd, &result, sizeof(result));
    }
}

static void enter(ffi_cif *abi, void *out, void **argv, void *data)
{
    const struct binding *b = data;
    struct frame f;
    f.id = b->id;
    for (unsigned i = 0; i < abi->nargs; ++i) f.args[i] = *(uint64_t *)argv[i];
    const size_t n = bytes(abi->nargs);
    if (b->endpoint->fd < 0) {
        *(uint64_t *)out = dispatch(b->endpoint, &f, n);
    } else {
        send_record(b->endpoint->fd, &f, n);
        if (receive(b->endpoint->fd, out, sizeof(uint64_t)) != sizeof(uint64_t)) abort();
    }
}

void bind_service(struct binding *b, const struct endpoint *e, unsigned id)
{
    const struct service *s = lookup(e, id);
    assert(s && s->count <= capacity);
    b->id = id;
    b->endpoint = e;
    for (unsigned i = 0; i < s->count; ++i) b->types[i] = &ffi_type_uint64;
    if (ffi_prep_cif(&b->abi, FFI_WIN64, s->count, &ffi_type_uint64, b->types) != FFI_OK) abort();
    b->closure = ffi_closure_alloc(sizeof(ffi_closure), &b->code);
    if (!b->closure || ffi_prep_closure_loc(b->closure, &b->abi, enter, b, b->code) != FFI_OK) abort();
}

void unbind_service(struct binding *b)
{
    ffi_closure_free(b->closure);
}
