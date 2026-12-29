/* Render/1 client for a ring mapped directly between a native guest and the GPU
 * worker. Header-only, freestanding x86-64 C11, no libc. The protocol peer is
 * worker.c.
 *
 *   static rbt_render_client client;   (about 33 KiB: keep it off the stack)
 *   rbt_render_init(&client);
 *   int64_t serial = rbt_render_submit(&client, commands, size, grants, count, 0, 1);
 *   int rc = rbt_render_wait(&client, &completion, buffer, sizeof buffer, &length);
 *   rbt_render_close(&client);
 *
 * Submission is asynchronous and bounded: -11 means take a completion, or wait,
 * and then retry. Completions arrive in submission order, one per submission.
 * Commands are an RGCS stream (rbt-gpu src/Render/Codec.fs). The provider closes
 * its device on the first failed batch, so every later batch fails too. The one
 * exception is a readback that ran but could not be delivered: it also completes
 * as a failure, but the device survives.
 *
 * An envelope may be up to 4 MiB, but the client only embeds staging memory for
 * 32 KiB. To send larger ones, lend it a bigger buffer after init:
 *   rbt_render_set_staging(&client, memory, RBT_RENDER_STAGING_BYTES(envelope));
 *
 * A request that fits in one ring slot is sent inline. A longer one is a serial
 * plus one immutable kernel snapshot (a grant) of the whole envelope. Readbacks
 * return as grants too. The kernel holds one unconsumed grant per direction and
 * drops both on disconnect.
 *
 * Errors: -11 again, -12 no memory for a grant, -32 closed, -22 bad argument,
 * -71 protocol violation, -90 too large (for the staging memory or at all), or
 * readback buffer too small. -71 and
 * unexpected transport errors close the client.
 * A client is used by one thread at a time.
 */
#ifndef RBT_RENDER_CLIENT_H
#define RBT_RENDER_CLIENT_H

#include <stddef.h>
#include <stdint.h>
#include "../dotnet-pal/rbt_ring.h"

#define RBT_RENDER_MAGIC          0x31444e52U
#define RBT_RENDER_LANE           1U     /* the only lane of a dedicated ring */
#define RBT_RENDER_TAG_CLOSE      0x200U
#define RBT_RENDER_SERIAL_BYTES   4U
#define RBT_RENDER_HEADER_BYTES   16U
#define RBT_RENDER_MAX_ENVELOPE   4194304U /* one whole ring grant */
#define RBT_RENDER_EMBEDDED_ENVELOPE 32768U /* the largest without set_staging */
/* Staging memory needed for an envelope of the given size. */
#define RBT_RENDER_STAGING_BYTES(envelope) ((size_t)RBT_RENDER_SERIAL_BYTES + (envelope))
#define RBT_RENDER_MAX_GRANTS     1024U
#define RBT_RENDER_MAX_READBACK   RBT_RING_MAX_GRANT
/* One ring of completions, so the worker never blocks on a reply. */
#define RBT_RENDER_MAX_IN_FLIGHT  RBT_RING_SLOTS

enum {
    RBT_RENDER_FAILURE  = 0,
    RBT_RENDER_READBACK = 1, /* value = byte count */
    RBT_RENDER_IMAGE    = 2, /* value = image ticket */
    RBT_RENDER_SUCCESS  = 3
};

typedef struct rbt_render_grant {
    const void *data;
    uint32_t size;
} rbt_render_grant;

typedef struct rbt_render_completion {
    uint32_t serial;
    uint32_t kind;
    uint32_t backend; /* 1 software, 2 virgl */
    uint32_t value;
} rbt_render_completion;

_Static_assert(sizeof(rbt_render_completion) == 16U, "completion wire size");
_Static_assert(RBT_RENDER_MAX_ENVELOPE == RBT_RING_MAX_GRANT, "an envelope is one grant");

typedef struct rbt_render_client {
    rbt_ring ring;
    uint32_t submitted; /* last serial accepted; the first is 1 */
    uint32_t completed; /* last serial completed */
    uint32_t readback;  /* last serial submitted with reads_back, or 0 */
    uint8_t *staging;      /* lent by the caller, or NULL to use message */
    size_t   staging_size;
    uint8_t  message[RBT_RENDER_SERIAL_BYTES + RBT_RENDER_EMBEDDED_ENVELOPE];
} rbt_render_client;

static inline void rbt_render_init(rbt_render_client *c) {
    rbt_ring_init(&c->ring, (void *)(uintptr_t)RBT_RING_WORKER_BASE);
    c->submitted = c->completed = c->readback = 0;
    c->staging = NULL;
    c->staging_size = 0;
}

/* Assemble later requests in the caller's private memory instead of the embedded
 * buffer, or in the embedded buffer again if memory is NULL and size is 0. The
 * client overwrites the memory on every submission and needs it until it is
 * replaced or the client is closed; it must not overlap any submitted input.
 * Returns 0 or -22. */
static inline int rbt_render_set_staging(rbt_render_client *c, void *memory, size_t size) {
    if ((memory == NULL) != (size == 0) || !rbt_ring_private(&c->ring, memory, size))
        return -RBT_RING_EINVAL;
    c->staging = (uint8_t *)memory;
    c->staging_size = size;
    return 0;
}

static inline int rbt_render_fail(rbt_render_client *c, int error) {
    (void)rbt_ring_close(&c->ring);
    return error;
}

/* The kernel stores a grant only into private pages that are already mapped
 * writable, so fault in every page without changing its contents. size > 0. */
static inline void rbt_render_touch(void *data, size_t size) {
    volatile uint8_t *bytes = (volatile uint8_t *)data;
    for (size_t i = 0; i < size; i += RBT_RING_PAGE_SIZE) bytes[i] = bytes[i];
    bytes[size - 1U] = bytes[size - 1U];
}

static inline uint8_t *rbt_render_put(uint8_t *out, const void *data, size_t size) {
    if (size != 0) rbt_ring_copy(out, data, size);
    return out + size;
}

static inline uint8_t *rbt_render_put32(uint8_t *out, uint32_t value) {
    return rbt_render_put(out, &value, sizeof value);
}

/* Accept one batch and return its serial (> 0) or a negative error. The input is
 * copied, so the caller may reuse it at once. present_texture is a client
 * texture handle, or 0 for none. Nothing was accepted when an error is returned.
 *
 * Set reads_back when the batch ends in a readback. A second one is refused with
 * -11 until the first completes, because the worker cannot queue two grants: an
 * undeclared overlapping readback may complete as a failure. A long request also
 * gets -11 while the worker has not consumed the previous one. Both cases imply a
 * batch in flight, so rbt_render_wait makes progress. After -12 it may not:
 * retry later or give up. */
static inline int64_t rbt_render_submit(
    rbt_render_client *c, const void *commands, size_t command_size,
    const rbt_render_grant *grants, uint32_t grant_count, uint32_t present_texture,
    int reads_back) {
    if (!commands || command_size == 0 || (grant_count != 0 && !grants)) return -RBT_RING_EINVAL;
    if (grant_count > RBT_RENDER_MAX_GRANTS || command_size > RBT_RENDER_MAX_ENVELOPE)
        return -RBT_RING_EMSGSIZE;

    /* Each size is bounded before it is added, so the total cannot wrap. */
    size_t used = RBT_RENDER_HEADER_BYTES + (size_t)grant_count * 4U + command_size;
    for (uint32_t i = 0; i < grant_count; i++) {
        if (grants[i].size != 0 && !grants[i].data) return -RBT_RING_EINVAL;
        if (grants[i].size > RBT_RENDER_MAX_ENVELOPE) return -RBT_RING_EMSGSIZE;
        used += grants[i].size;
    }
    size_t envelope = (used + 3U) & ~(size_t)3U;
    if (envelope > RBT_RENDER_MAX_ENVELOPE) return -RBT_RING_EMSGSIZE;
    uint8_t *message = c->staging ? c->staging : c->message;
    size_t room = c->staging ? c->staging_size : sizeof c->message;
    if (RBT_RENDER_STAGING_BYTES(envelope) > room) return -RBT_RING_EMSGSIZE;

    int rc = rbt_ring_usable(&c->ring);
    if (rc < 0) return rc;
    if (rbt_ring_disconnected(&c->ring) || c->submitted == UINT32_MAX) return -RBT_RING_EPIPE;
    if (c->submitted - c->completed >= RBT_RENDER_MAX_IN_FLIGHT) return -RBT_RING_EAGAIN;
    if (reads_back && c->readback > c->completed) return -RBT_RING_EAGAIN;

    uint8_t *out = rbt_render_put32(message, c->submitted + 1U);
    out = rbt_render_put32(out, RBT_RENDER_MAGIC);
    out = rbt_render_put32(out, (uint32_t)command_size);
    out = rbt_render_put32(out, grant_count);
    out = rbt_render_put32(out, present_texture);
    for (uint32_t i = 0; i < grant_count; i++) out = rbt_render_put32(out, grants[i].size);
    out = rbt_render_put(out, commands, command_size);
    for (uint32_t i = 0; i < grant_count; i++)
        out = rbt_render_put(out, grants[i].data, grants[i].size);
    for (size_t i = used; i < envelope; i++) *out++ = 0;

    int64_t n = RBT_RENDER_SERIAL_BYTES + envelope <= RBT_RING_MAX_DATA
        ? rbt_ring_send(&c->ring, RBT_RENDER_LANE, message, RBT_RENDER_SERIAL_BYTES + envelope)
        : rbt_ring_send_cap(&c->ring, RBT_RENDER_LANE, message, RBT_RENDER_SERIAL_BYTES,
                            message + RBT_RENDER_SERIAL_BYTES, envelope);
    if (n == -RBT_RING_EAGAIN || n == -RBT_RING_ENOMEM || n == -RBT_RING_EPIPE) return n;
    if (n < 0) return rbt_render_fail(c, (int)n);
    c->submitted++;
    if (reads_back) c->readback = c->submitted;
    return (int64_t)c->submitted;
}

/* grant is the number of bytes in the grant that came with the completion. */
static inline int rbt_render_completion_valid(
    const rbt_render_client *c, uint32_t tag, int64_t size, size_t grant,
    const rbt_render_completion *r) {
    if (tag != RBT_RENDER_LANE || size != (int64_t)sizeof *r) return 0;
    if (c->completed == c->submitted || r->serial != c->completed + 1U) return 0;
    if (r->backend != 1U && r->backend != 2U) return 0;
    switch (r->kind) {
    case RBT_RENDER_FAILURE:
    case RBT_RENDER_SUCCESS:  return grant == 0 && r->value == 0;
    case RBT_RENDER_READBACK: return grant != 0 && r->value == grant;
    case RBT_RENDER_IMAGE:    return grant == 0 && r->value != 0;
    default:                  return 0;
    }
}

/* Take the next completion without blocking. Returns 0 with *out filled, -11
 * when none is ready, or another negative error. Completions queued before a
 * disconnect are still returned, up to the first undelivered readback.
 *
 * Readback bytes are stored in the caller's private buffer, and *length (which
 * may be NULL) is their count, 0 for other completions. If capacity is too small
 * the result is -90, *length is the capacity needed, and the completion stays
 * queued for a retry. *out is unchanged on error; after errors other than -11
 * and -90 the buffer contents are unspecified. */
static inline int rbt_render_poll(rbt_render_client *c, rbt_render_completion *out,
                                  void *buffer, size_t capacity, size_t *length) {
    if (length) *length = 0;
    if (!out || (capacity != 0 && !buffer)) return -RBT_RING_EINVAL;
    if (!rbt_ring_private(&c->ring, buffer, capacity)) return -RBT_RING_EINVAL;

    uint32_t tag = 0;
    size_t grant = 0;
    rbt_render_completion next;
    /* Offer no room first: that reports the size of a grant without taking it,
     * so only the pages it needs are touched. */
    int64_t n = rbt_ring_recv_cap(&c->ring, &tag, &next, sizeof next, NULL, 0, &grant);
    if (n == -RBT_RING_EMSGSIZE && grant != 0) {
        size_t needed = grant;
        if (needed > capacity) {
            if (length) *length = needed;
            return -RBT_RING_EMSGSIZE;
        }
        rbt_render_touch(buffer, needed);
        n = rbt_ring_recv_cap(&c->ring, &tag, &next, sizeof next, buffer, needed, &grant);
    }
    if (n == -RBT_RING_EAGAIN || n == -RBT_RING_EPIPE) return (int)n;
    /* The peer sent an oversized completion, or changed it between the calls. */
    if (n == -RBT_RING_EMSGSIZE) return rbt_render_fail(c, -RBT_RING_EPROTO);
    if (n < 0) return rbt_render_fail(c, (int)n);
    if (!rbt_render_completion_valid(c, tag, n, grant, &next))
        return rbt_render_fail(c, -RBT_RING_EPROTO);
    c->completed = next.serial;
    *out = next;
    if (length) *length = grant;
    return 0;
}

/* Block for the next completion, yielding to the worker. Like rbt_render_poll,
 * except that -11 means no batch is in flight. */
static inline int rbt_render_wait(rbt_render_client *c, rbt_render_completion *out,
                                  void *buffer, size_t capacity, size_t *length) {
    for (;;) {
        int rc = rbt_render_poll(c, out, buffer, capacity, length);
        if (rc != -RBT_RING_EAGAIN || c->submitted == c->completed) return rc;
        rc = rbt_ring_wait(&c->ring, RBT_RING_READ);
        if (rc < 0 && rc != -RBT_RING_EAGAIN && rc != -RBT_RING_EPIPE)
            return rbt_render_fail(c, rc);
    }
}

/* Ask the worker to drop this client's device, then disconnect. Outstanding
 * completions are lost: wait for them first. Idempotent. */
static inline void rbt_render_close(rbt_render_client *c) {
    /* If the ring is full, the disconnect alone is enough. */
    uint32_t serial = 0;
    (void)rbt_ring_send(&c->ring, RBT_RENDER_LANE | RBT_RENDER_TAG_CLOSE,
                        &serial, sizeof serial);
    (void)rbt_ring_close(&c->ring);
}

#endif /* RBT_RENDER_CLIENT_H */
