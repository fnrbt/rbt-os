#ifndef RBT_USER_CAPS_H
#define RBT_USER_CAPS_H

#include <stdint.h>

typedef int64_t cap_handle;
typedef struct { int64_t value, status; } cap_result;

enum { CAP_ROOT = 0, CAP_DESCRIBE = 0, CAP_RELEASE = 1, CAP_TEXT_ARG = 1 << 16,
       CAP_QUEUE = 1 << 17, CAP_FINISH = 1 << 18, CAP_CANCEL = 1 << 19 };
enum { CAP_WORD = 1, CAP_TEXT = 2, CAP_OBJECT = 4, CAP_MODULE = 8 };
enum { CAP_OK, CAP_CLOSED, CAP_UNKNOWN, CAP_BAD_TYPE, CAP_EXHAUSTED, CAP_DENIED };

/* A 64-byte aligned name always fits within one 4 KiB page. */
typedef struct { _Alignas(64) char bytes[64]; } cap_name;

/* RDX is a signed word (or byte count) on entry and a separate status on
 * return. Every bit pattern in RAX, including -1, can be a valid result. */
static inline cap_result cap_invoke(cap_handle target, uint32_t method,
                                    int64_t arg, const cap_name *name) {
    register const cap_name *buffer __asm__("r10") = name;
    int64_t value = 0xd0;
    __asm__ volatile("syscall"
                     : "+a"(value), "+d"(arg)
                     : "D"(target), "S"((int64_t)method), "r"(buffer)
                     : "rcx", "r11", "cc", "memory");
    return (cap_result){ value, arg };
}

static inline cap_result cap_word(cap_handle target, uint16_t method, int64_t arg) {
    return cap_invoke(target, method, arg, 0);
}

static inline cap_result cap_text(cap_handle target, uint32_t method, const cap_name *name) {
    unsigned n = 0;
    while (n < sizeof name->bytes && name->bytes[n]) ++n;
    return cap_invoke(target, method | CAP_TEXT_ARG, n, name);
}

static inline cap_result cap_release(cap_handle target) {
    return cap_word(target, CAP_RELEASE, 0);
}

/* Discard all answers in the ticket's batch, not the effects of the calls.
 * CAP_OK means the route is ready for reuse. A stale ticket is CAP_CLOSED. */
static inline cap_result cap_cancel(cap_handle ticket) {
    return cap_invoke(ticket, CAP_CANCEL, 0, 0);
}

/* Describe by ordinal until the host reports CAP_UNKNOWN. On success the
 * result is the receiver's method ID, not the ordinal or the packed entry. */
static inline cap_result cap_lookup(cap_handle target, const char *name,
                                    uint8_t input, uint8_t output) {
    cap_name spelling;
    for (int64_t ordinal = 0; ; ++ordinal) {
        cap_result entry = cap_invoke(target, CAP_DESCRIBE, ordinal, &spelling);
        if (entry.status != CAP_OK) return entry;
        for (unsigned i = 0; i < sizeof spelling.bytes; ++i) {
            if (spelling.bytes[i] != name[i]) break;
            if (name[i]) continue;
            uint16_t id = (uint16_t)entry.value;
            if (id <= CAP_RELEASE || (uint8_t)(entry.value >> 16) != input ||
                (uint8_t)(entry.value >> 24) != output)
                return (cap_result){ 0, CAP_BAD_TYPE };
            return (cap_result){ id, CAP_OK };
        }
    }
}

#ifdef RBT_RING_H
/* Optional zero-syscall Ring-3 <-> Ring-3 capability invocation over rbt_ring.
 * Encodes (target, method, arg) in a 24-byte ring message (tag = 0x43415031 "CAP1")
 * and receives a 16-byte cap_result reply with zero per-call syscalls when uncontended
 * (0x10B0 doorbell ONLY when the peer is parked). */
#define CAP_RING_TAG_CALL  0x43415031U /* "CAP1" */
#define CAP_RING_TAG_REPLY 0x43415032U /* "CAP2" */

typedef struct cap_ring_req {
    cap_handle target;
    uint32_t   method;
    uint32_t   reserved;
    int64_t    arg;
} cap_ring_req;

static inline int64_t cap_ring_send_word(rbt_ring *r, cap_handle target, uint32_t method, int64_t arg) {
    cap_ring_req req = { target, method, 0U, arg };
    return rbt_ring_send(r, CAP_RING_TAG_CALL, &req, sizeof(req));
}

static inline int64_t cap_ring_recv_result(rbt_ring *r, cap_result *out) {
    uint32_t tag = 0U;
    int64_t n = rbt_ring_recv(r, &tag, out, sizeof(*out));
    if (n < 0) return n;
    if (tag != CAP_RING_TAG_REPLY || (size_t)n != sizeof(*out)) return -RBT_RING_EPROTO;
    return n;
}
#endif

#endif
