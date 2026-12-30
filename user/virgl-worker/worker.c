#include <stdint.h>
#include <string.h>
#include "../dotnet-pal/rbt_pal.h"
#include "../dotnet-pal/rbt_ring.h"
#include "authority.h"

/* The ring link of the VirGL translator. The peer is always the trusted host.
 *
 * Every message, in both directions, is a tag and four LE uint32 words:
 *   [epoch, serial, value, payload bytes]
 * A payload of up to inline_max bytes follows the words in the same slot. A longer
 * one leaves the slot with the words alone and travels beside it: from the host as
 * one ring grant of exactly that size, and to the host as an SHM moved over
 * endpoint 6. That channel message has the same tag and words, and is queued first.
 *
 * Any error closes the ring. The stream cannot be resynchronized, and the host must
 * see it end instead of waiting for an answer that will never come. */
enum { worker_chan = RBT_PAL_PIPE_CAP_DEFAULT };
enum { header_words = 4, header_bytes = 16 };
enum { inline_max = RBT_RING_MAX_DATA - header_bytes };
enum { payload_max = 16 * 1024 * 1024 };
enum { page_bytes = 4096 };
enum { err_again = -RBT_RING_EAGAIN, err_closed = -RBT_RING_EPIPE };

_Static_assert(inline_max == 4064, "inline payload limit of the host contract");
_Static_assert((size_t)payload_max == RBT_RING_MAX_RECV_GRANT, "every payload fits one grant");

/* The worker is single threaded, so one ring and one buffer per direction suffice. */
static rbt_ring ring;
static enum { ring_unopened, ring_open, ring_shut } ring_state;

/* The message that worker_wait announced and worker_take has not returned yet. An
 * inline one is already consumed into incoming; a grant is still on the ring. */
static enum { pending_none, pending_inline, pending_grant } pending;
static size_t pending_size;
static uint32_t pending_tag;
static uint8_t incoming[RBT_RING_MAX_DATA];
static uint8_t outgoing[RBT_RING_MAX_DATA];

/* Proves and logs that the process has no route to Gpu/1. Returns 0 only then. Call it
 * once, before anything else here: the ring must be unopened and no PAL call in flight.
 * An unlogged proof is a failure too, because the host's log is its only evidence. */
int worker_isolate(void) {
    static const char proof[] = "[VGW1] isolated gpu=denied named=denied\n";
    static int called;
    if (called || ring_state != ring_unopened) return -RBT_EINVAL;
    called = 1;
    if (!vgw_isolated()) return -RBT_EPERM;
    int64_t size = sizeof proof - 1;
    return rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, proof, (size_t)size) == size ? 0 : err_closed;
}

static int open_ring(void) {
    if (ring_state == ring_unopened) {
        rbt_ring_init(&ring, (void *)RBT_RING_WORKER_BASE);
        ring_state = ring_open;
        /* Lane 0 is the host. Any other lane is an untrusted direct client. */
        if (rbt_ring_lane(&ring) != 0) {
            ring_state = ring_shut;
            (void)rbt_ring_close(&ring);
        }
    }
    return ring_state == ring_open ? 0 : err_closed;
}

/* Idempotent. A closed ring is never reopened. */
void worker_close(void) {
    if (open_ring() != 0) return;
    ring_state = ring_shut;
    pending = pending_none;
    (void)rbt_ring_close(&ring);
}

static int fail_ring(int64_t error) {
    worker_close();
    return (int)error;
}

/* Parks until an event is ready. Returns 0 or a negative error. */
static int wait_ring(int events) {
    int ready = rbt_ring_wait(&ring, events);
    return ready < 0 && ready != err_again ? ready : 0;
}

/* The kernel copies grants only through private pages that are already mapped
 * writable, so fault in every page without changing its contents. size > 0. */
static void touch_pages(void *data, size_t size) {
    volatile uint8_t *bytes = data;
    for (size_t i = 0; i < size; i += page_bytes) bytes[i] = bytes[i];
    bytes[size - 1] = bytes[size - 1];
}

/* Blocks for the next message and returns its payload size, or a negative error.
 * The caller passes a buffer of exactly that size to worker_take. */
int worker_wait(void) {
    int error = open_ring();
    if (error != 0) return error;
    if (pending != pending_none) return fail_ring(-RBT_EINVAL);
    for (;;) {
        /* Offering no room for a grant reports its size and leaves it queued. */
        size_t grant = 0;
        int64_t n = rbt_ring_recv_cap(&ring, &pending_tag, incoming, sizeof incoming, NULL, 0, &grant);
        if (n == -RBT_RING_EMSGSIZE && grant != 0) {
            /* A payload has only one valid form, so a short grant is an error. */
            if (grant <= inline_max || grant > payload_max) return fail_ring(-RBT_EINVAL);
            pending = pending_grant;
            pending_size = grant;
            return (int)grant;
        }
        if (n >= 0) {
            if (n < header_bytes) return fail_ring(-RBT_EINVAL);
            pending = pending_inline;
            pending_size = (size_t)n - header_bytes;
            return (int)pending_size;
        }
        if (n != err_again) return fail_ring(n);
        error = wait_ring(RBT_RING_READ);
        if (error != 0) return fail_ring(error);
    }
}

/* Takes the announced message, which must have this tag and size. Returns 0 or a
 * negative error, after which header and payload are unspecified. */
int worker_take(uint32_t tag, uint32_t *header, void *payload, int size) {
    int error = open_ring();
    if (error != 0) return error;
    if (!header || size < 0 || (size > 0 && !payload) ||
        pending == pending_none || (size_t)size != pending_size)
        return fail_ring(-RBT_EINVAL);

    if (pending == pending_grant) {
        size_t grant = 0;
        touch_pages(payload, (size_t)size);
        int64_t n = rbt_ring_recv_cap(&ring, &pending_tag, incoming, sizeof incoming,
                                      payload, (size_t)size, &grant);
        if (n < 0) return fail_ring(n);
        /* The words must stand alone, and the slot may have changed since the probe. */
        if (n != header_bytes || grant != (size_t)size) return fail_ring(-RBT_EINVAL);
    } else if (size > 0) {
        memcpy(payload, incoming + header_bytes, (size_t)size);
    }
    pending = pending_none;

    uint32_t words[header_words];
    memcpy(words, incoming, sizeof words);
    if (pending_tag != tag || words[3] != (uint32_t)size) return fail_ring(-RBT_EINVAL);
    memcpy(header, words, sizeof words);
    return 0;
}

/* Returns an unmapped SHM with the payload and a zeroed tail, or a negative error. */
static int64_t make_payload(const void *payload, size_t size) {
    size_t pages = (size + page_bytes - 1) / page_bytes;
    int64_t handle = rbt_pal_shm_create(
        pages, RBT_SHM_RIGHT_READ | RBT_SHM_RIGHT_WRITE | RBT_SHM_RIGHT_SEAL);
    if (handle <= 0) return -RBT_ENOMEM;
    uint64_t va;
    if (rbt_pal_shm_map(handle, 0, 0, pages, RBT_PROT_READWRITE, &va) == 0) {
        uint8_t *bytes = (uint8_t *)(uintptr_t)va;
        memcpy(bytes, payload, size);
        memset(bytes + size, 0, pages * page_bytes - size);
        if (rbt_pal_shm_unmap(bytes) == 0) return handle;
    }
    (void)rbt_pal_shm_close(handle);
    return -RBT_ENOMEM;
}

/* Sends one message. Returns 0 or a negative error. */
int worker_send(uint32_t tag, const uint32_t *header, const void *payload, int size) {
    int error = open_ring();
    if (error != 0) return error;
    if (!header || size < 0 || size > payload_max || (size > 0 && !payload) ||
        header[3] != (uint32_t)size)
        return fail_ring(-RBT_EINVAL);

    size_t length = header_bytes;
    memcpy(outgoing, header, header_bytes);
    if (size <= inline_max) {
        if (size > 0) memcpy(outgoing + header_bytes, payload, (size_t)size);
        length += (size_t)size;
    } else {
        int64_t handle = make_payload(payload, (size_t)size);
        if (handle < 0) return fail_ring(handle);
        /* Queued before the ring message that announces it. A successful move
         * transfers the handle to the host; after a refusal it is still ours. */
        if (rbt_pal_chan_send_cap(worker_chan, tag, outgoing, header_bytes,
                                  handle, RBT_SHM_SEND_FLAG_MOVE) < 0) {
            int send_error = *rbt_pal_errno();
            (void)rbt_pal_shm_close(handle);
            return fail_ring(send_error > 0 ? -send_error : err_closed);
        }
    }

    for (;;) {
        int64_t n = rbt_ring_send(&ring, tag, outgoing, length);
        if (n >= 0) return 0;
        if (n != err_again) return fail_ring(n);
        error = wait_ring(RBT_RING_WRITE);
        if (error != 0) return fail_ring(error);
    }
}
