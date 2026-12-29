/* Ring-3 probe for the dedicated Render/1 ring. PalProbe.runRingPair starts it
 * beside the GPU worker. Direct Gpu/1 access must be denied before anything is
 * submitted. It then proves that one device persists across submissions: a vertex
 * buffer created by one batch is written by the next, read back by a third, and
 * overwritten and destroyed by a fourth, after which a write to it must fail. The
 * upload and the readback each travel as one ring grant of more than 64 KiB, and
 * the readback must hold the bytes as they were at submission. Batches that are too
 * large must be refused locally without using up a serial or a ring slot. Last, a
 * message for another lane must end the connection unanswered. Exits 0 only when
 * every check passes. */
#include <stdint.h>
#include "../dotnet-pal/rbt_pal.h"
#include "render_client.h"

/* Each half is over 64 KiB too, so the second write starts beyond that offset. */
enum { buffer_id = 1, buffer_bytes = 132 * 1024, half_bytes = buffer_bytes / 2 };
/* Enough grants of the whole payload to exceed the 4 MiB envelope limit. */
enum { excess_grants = RBT_RENDER_MAX_ENVELOPE / buffer_bytes + 1 };
enum { usage_copy_src = 1, usage_copy_dst = 2, usage_vertex = 8 };
enum { op_create_buffer = 0x0001, op_destroy_buffer = 0x0002, op_write_buffer = 0x0003,
       op_read_buffer = 0x0004, op_wait_idle = 0x0302 };

/* An RGCS stream under construction. The probe's streams are far below cap. */
typedef struct { uint8_t bytes[128]; uint32_t size; } stream;

static rbt_render_client client;
/* Zero-initialized and filled at run time, so none of this is in the ELF file. */
static uint8_t payload[buffer_bytes];
static uint8_t readback[buffer_bytes];
/* Room for the header, two grant sizes, any stream and the whole payload. */
static uint8_t staging[RBT_RENDER_STAGING_BYTES(
    RBT_RENDER_HEADER_BYTES + 2U * 4U + sizeof(((stream *)0)->bytes) + buffer_bytes)];

/* The last term keeps bytes 64 KiB apart different, to catch offset wrapping. */
static uint8_t pattern(uint32_t i) {
    return (uint8_t)(i * 31U + (i >> 8) + (i >> 16) * 7U);
}

static void put(stream *s, uint64_t value, uint32_t size) {
    for (uint32_t i = 0; i < size; i++) s->bytes[s->size++] = (uint8_t)(value >> (8U * i));
}

static void begin(stream *s, uint32_t command_count) {
    s->size = 0;
    put(s, 0x53434752U, 4); /* "RGCS" */
    put(s, 1, 2);           /* version */
    put(s, 0, 2);           /* flags */
    put(s, command_count, 4);
}

static void create_buffer(stream *s) {
    put(s, op_create_buffer, 2);
    put(s, buffer_id, 8);
    put(s, buffer_bytes, 8);
    put(s, usage_copy_src | usage_copy_dst | usage_vertex, 4);
    put(s, 0, 4); /* empty label */
}

static void write_buffer(stream *s, uint64_t offset, uint32_t grant) {
    put(s, op_write_buffer, 2);
    put(s, buffer_id, 8);
    put(s, offset, 8);
    put(s, grant, 4);
}

/* Must be the last command of its batch. */
static void read_buffer(stream *s, uint64_t offset, uint32_t length) {
    put(s, op_read_buffer, 2);
    put(s, buffer_id, 8);
    put(s, offset, 8);
    put(s, length, 4);
}

static void destroy_buffer(stream *s) {
    put(s, op_destroy_buffer, 2);
    put(s, buffer_id, 8);
}

static void log_text(const char *text) {
    size_t size = 0;
    while (text[size] != '\0') size++;
    (void)rbt_pal_write_log(RBT_PAL_LOG_CAP_DEFAULT, text, size);
}

static int fail(const char *what, int code) {
    log_text("[RENDER-PROBE] FAIL: ");
    log_text(what);
    log_text("\n");
    rbt_render_close(&client);
    return code;
}

static int submit(const stream *s, const rbt_render_grant *grants, uint32_t count, int64_t serial) {
    return rbt_render_submit(&client, s->bytes, s->size, grants, count, 0, 0) == serial;
}

/* The batch must be refused as too large, with nothing sent and no serial used. */
static int refused(const stream *s, const rbt_render_grant *grants, uint32_t count) {
    uint32_t head = client.ring.tx_head;
    uint32_t submitted = client.submitted;
    return rbt_render_submit(&client, s->bytes, s->size, grants, count, 0, 0) == -RBT_RING_EMSGSIZE
        && client.ring.tx_head == head && client.submitted == submitted;
}

static int64_t submit_read(const stream *s) {
    return rbt_render_submit(&client, s->bytes, s->size, NULL, 0, 0, 1);
}

static int expect(uint32_t serial, uint32_t kind, uint32_t *backend) {
    rbt_render_completion done;
    if (rbt_render_wait(&client, &done, NULL, 0, NULL) != 0) return 0;
    if (*backend == 0) *backend = done.backend;
    return done.serial == serial && done.kind == kind && done.backend == *backend;
}

int main(int argc, char **argv) {
    (void)argc;
    (void)argv;
    stream s;
    uint32_t backend = 0;
    for (uint32_t i = 0; i < buffer_bytes; i++) payload[i] = pattern(i);
    const rbt_render_grant halves[2] = {
        { payload, half_bytes },
        { payload + half_bytes, half_bytes },
    };
    /* The same bytes repeated: each grant is legal, only their sum is not. */
    static rbt_render_grant excess[excess_grants];
    for (uint32_t i = 0; i < excess_grants; i++) {
        excess[i].data = payload;
        excess[i].size = buffer_bytes;
    }
    _Static_assert(half_bytes > 65536, "each upload must exceed 64 KiB");
    _Static_assert(half_bytes > RBT_RENDER_EMBEDDED_ENVELOPE, "uploads need lent staging");
    _Static_assert(excess_grants <= RBT_RENDER_MAX_GRANTS, "only the total may be excessive");

    rbt_render_init(&client);
    if (rbt_ring_usable(&client.ring) != 0) return fail("ring", 14);
    if (rbt_ring_lane(&client.ring) != RBT_RENDER_LANE) return fail("ring is not dedicated", 15);

    /* The ring must be this client's only path to the GPU. Clear errno first so
     * that a stale EPERM cannot pass for a denial. */
    rbt_pal_gpu_caps_t caps;
    *rbt_pal_errno() = 0;
    if (rbt_pal_gpu_caps(RBT_PAL_GPU_CAP_DEFAULT, &caps) != -1 || *rbt_pal_errno() != RBT_EPERM)
        return fail("direct Gpu/1 not denied", 19);
    *rbt_pal_errno() = 0;
    if (rbt_pal_gpu_open_session(RBT_PAL_GPU_CAP_DEFAULT) != -1 || *rbt_pal_errno() != RBT_EPERM)
        return fail("Gpu/1 open_session not denied", 33);

    /* Queue four batches before taking any completion. They need four of the
     * sixteen ring slots and one grant, so none may be refused. */
    begin(&s, 1);
    create_buffer(&s);
    if (!submit(&s, NULL, 0, 1)) return fail("submit create", 10);

    begin(&s, 2);
    write_buffer(&s, 0, 0);
    write_buffer(&s, half_bytes, 1);
    /* Too large for the embedded staging memory, then for any envelope. */
    if (!refused(&s, halves, 2)) return fail("write over embedded staging", 29);
    if (!refused(&s, excess, excess_grants)) return fail("grants over 4 MiB", 30);
    if (rbt_render_set_staging(&client, staging, sizeof staging) != 0)
        return fail("set staging", 31);
    /* Still too large. The lent memory is far below 4 MiB, so this does not tell
     * the envelope limit from the staging limit; it shows that both paths refuse. */
    if (!refused(&s, excess, excess_grants)) return fail("grants over 4 MiB, lent staging", 32);
    /* The same batch now succeeds, with the serial that follows the create. */
    if (!submit(&s, halves, 2, 2)) return fail("submit write", 11);

    /* Overwrite both the caller's bytes and the staging copy that was granted.
     * The worker must still see the snapshot taken at submission. */
    for (uint32_t i = 0; i < buffer_bytes; i++) payload[i] ^= 0xffU;
    for (uint32_t i = 0; i < sizeof staging; i++) staging[i] ^= 0xffU;

    begin(&s, 1);
    read_buffer(&s, 0, buffer_bytes);
    if (submit_read(&s) != 3) return fail("submit read", 16);
    /* Only one readback may be outstanding. */
    if (submit_read(&s) != -RBT_RING_EAGAIN) return fail("second readback admitted", 17);

    /* Overwrite the start of the buffer, now inverted in payload, and destroy it.
     * The queued readback must not change. This batch must fit in a ring slot,
     * because the write batch may still hold the only grant. */
    const rbt_render_grant scribble = { payload, 256 };
    begin(&s, 3);
    write_buffer(&s, 0, 0);
    destroy_buffer(&s);
    put(&s, op_wait_idle, 2);
    if (!submit(&s, &scribble, 1, 4)) return fail("submit destroy", 12);

    if (!expect(1, RBT_RENDER_SUCCESS, &backend)) return fail("create completion", 20);
    if (!expect(2, RBT_RENDER_SUCCESS, &backend)) return fail("write completion", 21);

    /* A short buffer must report the size and leave the readback queued. */
    rbt_render_completion done;
    size_t length = 0;
    if (rbt_render_wait(&client, &done, readback, half_bytes, &length) != -RBT_RING_EMSGSIZE
        || length != buffer_bytes)
        return fail("short readback buffer", 25);
    if (rbt_render_wait(&client, &done, readback, sizeof readback, &length) != 0
        || done.serial != 3 || done.kind != RBT_RENDER_READBACK || done.backend != backend
        || done.value != buffer_bytes || length != buffer_bytes)
        return fail("read completion", 26);
    for (uint32_t i = 0; i < buffer_bytes; i++)
        if (readback[i] != pattern(i))
            return fail(i < half_bytes ? "first grant bytes" : "second grant bytes", 27);

    if (!expect(4, RBT_RENDER_SUCCESS, &backend)) return fail("destroy completion", 22);

    /* Well-formed and in bounds, so only the stale handle can make it fail. */
    begin(&s, 1);
    write_buffer(&s, 0, 0);
    if (!submit(&s, halves, 1, 5)) return fail("submit stale write", 13);
    if (!expect(5, RBT_RENDER_FAILURE, &backend)) return fail("stale write accepted", 23);

    /* Nothing is in flight, so no further completion may be queued. A failed
     * batch ends the device but not the ring. */
    if (rbt_render_poll(&client, &done, NULL, 0, NULL) != -RBT_RING_EAGAIN)
        return fail("extra completion", 24);

    /* This ring has no authority over any other lane: the worker must hang up
     * without a reply. The client API cannot do this, so use the ring itself. */
    const uint32_t serial = 6;
    if (rbt_ring_send(&client.ring, RBT_RENDER_LANE + 1U, &serial, sizeof serial)
        != (int64_t)sizeof serial)
        return fail("send on wrong lane", 18);
    if (rbt_ring_wait(&client.ring, RBT_RING_READ) != -RBT_RING_EPIPE)
        return fail("wrong lane answered", 28);

    rbt_render_close(&client);
    log_text(backend == 2 ? "[RENDER-PROBE] PASS backend=virgl\n"
                          : "[RENDER-PROBE] PASS backend=software\n");
    return 0;
}
