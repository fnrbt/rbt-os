#include <stdint.h>
#include <string.h>
#include "../dotnet-pal/rbt_pal.h"
#include "../dotnet-pal/rbt_ring.h"

/* openChanWorker grants endpoint 6; endpoint 10 is reserved for PAL RPC.
 * The channel carries only readback SHM for a multiplexing host. Requests and
 * completions use the ring, and so do the bulk bytes of a dedicated client. */
enum { worker_chan = RBT_PAL_PIPE_CAP_DEFAULT, sidecar_tag = 2 };

/* A ring tag is a lane index, plus tag_close to end that lane. When the peer is
 * the trusted host it multiplexes lanes. When the peer is a client mapped directly
 * onto the ring, its tags are untrusted and must match the lane in the kernel
 * status page. Both send a request as one message: the serial and the client bytes
 * inline, or only the serial with the client bytes as one immutable ring grant.
 * The host's grants go up to RBT_RING_MAX_RECV_GRANT. A direct client's grants, and
 * the grants sent from here, stop at RBT_RING_MAX_GRANT. */
enum { max_lane = 8, tag_close = 0x200 };
/* Never on the wire, where it is refused like any unknown flag. worker_recv adds it
 * to a checked close from the multiplexing host, whose lanes can be opened again. */
enum { tag_recycle = 0x400 };
/* Opens a lane that must run on the GPU. Accepted only from the multiplexing host,
 * never with another flag, and as empty as a close. */
enum { tag_accelerated = 0x800 };
enum { serial_bytes = 4 };
enum { max_readback_bytes = 64 * 1024 * 1024 };
enum { max_extent = 16384 }; /* Render.maxReadbackExtent */
enum { wait_read = 1, wait_write = 2 };
enum { err_again = -11, err_closed = -32 };
enum { kind_failure, kind_readback, kind_image, kind_success };

/* What the VirGL device needs from Gpu/1 for each submission. */
enum { min_gpu_resources = 16, min_gpu_submit_bytes = 65504 };

/* Returns the Gpu/1 capability, 0 if no GPU is ready, or -1 if the caps call
 * fails or a ready GPU offers less than the device needs. Call it only once a
 * request needs a device: the GPU may be bound after this process starts. */
int64_t worker_gpu_cap(void) {
    rbt_pal_gpu_caps_t caps;
    if (rbt_pal_gpu_caps(RBT_PAL_GPU_CAP_DEFAULT, &caps) != 0) return -1;
    if (!caps.ready) return 0;
    if (caps.max_resources < min_gpu_resources || caps.max_submit_bytes < min_gpu_submit_bytes)
        return -1;
    return RBT_PAL_GPU_CAP_DEFAULT;
}

/* The worker is single threaded, so one ring and one message buffer suffice. */
static rbt_ring ring;
static enum { ring_unopened, ring_open, ring_shut } ring_state;

/* From the kernel status page: 0 when the host multiplexes lanes, otherwise the
 * only lane this ring may use. */
static uint32_t dedicated_lane;

static int lane_allowed(uint32_t lane) {
    if (lane < 1 || lane > max_lane) return 0;
    return dedicated_lane == 0 || lane == dedicated_lane;
}

/* The inline part of a request. Grants go straight into the caller's frame. */
static uint8_t message[RBT_RING_MAX_DATA];

/* The kernel copies grants only through private pages that are already mapped
 * writable, so fault in every page without changing its contents. size > 0. */
static void touch_pages(void *data, size_t size) {
    volatile uint8_t *bytes = data;
    for (size_t i = 0; i < size; i += 4096) bytes[i] = bytes[i];
    bytes[size - 1] = bytes[size - 1];
}

static int open_ring(void) {
    if (ring_state == ring_unopened) {
        rbt_ring_init(&ring, (void *)RBT_RING_WORKER_BASE);
        ring_state = ring_open;
        dedicated_lane = rbt_ring_lane(&ring);
        if (dedicated_lane > max_lane) {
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
    (void)rbt_ring_close(&ring);
}

/* The stream cannot be resynchronized after an error, so the host must see it
 * end instead of waiting for a completion that will never come. */
static int fail_ring(int64_t error) {
    worker_close();
    return (int)error;
}

/* Parks until an event is ready. Returns 0 or a negative error. */
static int wait_ring(int events) {
    int ready = rbt_ring_wait(&ring, events);
    return ready < 0 && ready != err_again ? ready : 0;
}

/* Blocks for one message: its inline part goes to message, a grant to frame.
 * Returns the inline length or a negative error. */
static int64_t recv_message(uint32_t *tag, void *frame, size_t capacity, size_t *grant_size) {
    for (;;) {
        /* Offer no room for a grant first: that reports its size without taking
         * it, so only the pages it needs are touched. */
        int64_t n = rbt_ring_recv_cap(&ring, tag, message, sizeof message, NULL, 0, grant_size);
        if (n == -RBT_RING_EMSGSIZE && *grant_size != 0) {
            size_t needed = *grant_size;
            if (needed > capacity) return -RBT_EINVAL;
            touch_pages(frame, needed);
            /* The peer can change the message in between. The kernel still bounds
             * the copy, and everything is checked again after this call. */
            n = rbt_ring_recv_cap(&ring, tag, message, sizeof message, frame, needed, grant_size);
        }
        if (n != err_again) return n;
        int error = wait_ring(wait_read);
        if (error != 0) return error;
    }
}

/* Returns the client byte count, excluding the serial. tag is the checked lane,
 * plus tag_close for a close message, which has serial 0 and no client bytes, plus
 * tag_recycle if that close came from the multiplexing host. Or it is the lane plus
 * tag_accelerated, only from the multiplexing host, also with serial 0 and no bytes.
 * Any error closes the ring, including a request longer than capacity, or a
 * dedicated client that names a lane other than its own. After an error the
 * frame contents are unspecified. */
int worker_recv(uint32_t *tag, uint32_t *serial, void *frame, int capacity) {
    if (!tag || !serial || capacity < 0 || (capacity > 0 && !frame)) return -RBT_EINVAL;
    int error = open_ring();
    if (error != 0) return error;

    uint32_t message_tag = 0;
    size_t grant_size = 0;
    int64_t n = recv_message(&message_tag, frame, (size_t)capacity, &grant_size);
    if (n < 0) return fail_ring(n);

    /* Unknown flags are left in the lane here, so they are rejected too. */
    const uint32_t control_flags = (uint32_t)tag_close | (uint32_t)tag_accelerated;
    uint32_t control = message_tag & control_flags;
    if (n < serial_bytes || !lane_allowed(message_tag & ~control_flags))
        return fail_ring(-RBT_EINVAL);
    if (control == control_flags) return fail_ring(-RBT_EINVAL);
    /* The kernel's lane, not the message, says whether the peer is the host. */
    if (control == tag_accelerated && dedicated_lane != 0) return fail_ring(-RBT_EINVAL);
    /* A grant replaces the inline bytes; it never adds to them. */
    if (grant_size != 0 && n != serial_bytes) return fail_ring(-RBT_EINVAL);

    uint32_t message_serial;
    memcpy(&message_serial, message, sizeof message_serial);
    size_t length = grant_size != 0 ? grant_size : (size_t)n - serial_bytes;
    if (control != 0 && (length != 0 || message_serial != 0))
        return fail_ring(-RBT_EINVAL);
    if (length > (size_t)capacity) return fail_ring(-RBT_EINVAL);

    if (grant_size == 0 && length > 0) memcpy(frame, message + serial_bytes, length);
    /* Everything is validated: only now can a flag be added, from the kernel's lane. */
    if (control == tag_close && dedicated_lane == 0) message_tag |= tag_recycle;
    *tag = message_tag;
    *serial = message_serial;
    return (int)length;
}

static int64_t make_surface(const void *bgra, size_t size) {
    size_t pages = (size + 4095) / 4096;
    int64_t handle = rbt_pal_shm_create(
        pages, RBT_SHM_RIGHT_READ | RBT_SHM_RIGHT_WRITE | RBT_SHM_RIGHT_SEAL);
    if (handle <= 0) return -1;
    uint64_t va;
    if (rbt_pal_shm_map(handle, 0, 0, pages, RBT_PROT_READWRITE, &va) == 0) {
        memcpy((void *)va, bgra, size);
        if (rbt_pal_shm_unmap((void *)va) == 0) return handle;
    }
    rbt_pal_shm_close(handle);
    return -1;
}

/* 0, 0 for a generic buffer readback, or the extent of tightly packed BGRA8. */
static int extent_valid(uint32_t width, uint32_t height, int size) {
    if (width == 0 && height == 0) return 1;
    return width != 0 && height != 0 && width <= max_extent && height <= max_extent &&
           (uint64_t)width * height * 4 == (uint64_t)size;
}

/* Invalid arguments return -EINVAL and send nothing. Transport errors close the
 * ring. If a readback cannot be delivered, the peer gets a failure completion and
 * this returns 0, since the request was answered. Only the sidecar of a
 * multiplexing host carries the extent; a dedicated client does not receive it. */
int worker_reply(uint32_t lane, uint32_t serial, uint32_t kind, uint32_t backend,
                 uint32_t ticket, const void *data, int size,
                 uint32_t width, uint32_t height) {
    if (lane < 1 || lane > max_lane || (backend != 1 && backend != 2)) return -RBT_EINVAL;
    if (kind == kind_readback ? !extent_valid(width, height, size) : (width | height) != 0)
        return -RBT_EINVAL;
    switch (kind) {
    case kind_readback:
        if (!data || size < 1 || size > max_readback_bytes || ticket != 0) return -RBT_EINVAL;
        break;
    case kind_image:
        if (size != 0 || ticket == 0) return -RBT_EINVAL;
        break;
    case kind_failure:
    case kind_success:
        if (size != 0 || ticket != 0) return -RBT_EINVAL;
        break;
    default:
        return -RBT_EINVAL;
    }
    int error = open_ring();
    if (error != 0) return error;
    if (!lane_allowed(lane)) return -RBT_EINVAL;

    uint32_t completion[4] = {serial, kind, backend, ticket};
    if (kind == kind_readback && dedicated_lane != 0) {
        /* Wait for a slot first: only this side fills slots, so any refusal
         * after that is about the grant (one is still unconsumed, no memory, or
         * over 4 MiB). No ring event reports that a grant was consumed, so
         * waiting could spin or deadlock. Answer with a failure instead. A lost
         * peer is reported by the plain send below. */
        error = wait_ring(wait_write);
        if (error != 0) return fail_ring(error);
        touch_pages((void *)(uintptr_t)data, (size_t)size);
        completion[3] = (uint32_t)size;
        if (rbt_ring_send_cap(&ring, lane, completion, sizeof completion,
                              data, (size_t)size) >= 0)
            return 0;
        completion[1] = kind_failure;
        completion[3] = 0;
    } else if (kind == kind_readback) {
        int64_t handle = make_surface(data, (size_t)size);
        if (handle > 0) {
            /* The sidecar must be queued before the completion that names it.
             * A successful move transfers the handle to the host. */
            const uint32_t header[3] = {serial, width, height};
            if (rbt_pal_chan_send_cap(worker_chan, sidecar_tag, header, sizeof header,
                                      handle, RBT_SHM_SEND_FLAG_MOVE) < 0) {
                int send_error = *rbt_pal_errno();
                rbt_pal_shm_close(handle);
                return fail_ring(send_error > 0 ? -send_error : err_closed);
            }
            completion[3] = (uint32_t)size;
        } else {
            completion[1] = kind_failure;
        }
    }

    for (;;) {
        int64_t n = rbt_ring_send(&ring, lane, completion, sizeof completion);
        if (n >= 0) return 0;
        if (n != err_again) return fail_ring(n);
        error = wait_ring(wait_write);
        if (error != 0) return fail_ring(error);
    }
}
