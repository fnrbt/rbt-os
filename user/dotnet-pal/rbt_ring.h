/* Ring-3 to ring-3 SPSC message ring: zero syscalls while uncontended.
 *
 * Self-contained, header-only, freestanding x86-64 C11 (gcc or clang, no libc).
 *
 * Each endpoint sees the same 35-page layout from its own side:
 *   page  0       own control   RW
 *   page  1       peer control  RO
 *   page  2       kernel status RO  (uint32 at 0, nonzero = disconnected;
 *                                    uint32 at 4, trusted lane)
 *   pages 3..18   own tx slots  RW
 *   pages 19..34  peer tx slots RO  (our rx)
 * Control page: uint32 head at 0, tail at 64, waiting mask at 128. An
 * endpoint's head publishes its own tx slots; its tail consumes the peer's.
 * Cursors are free-running modulo 2^32.
 *
 * Trust: everything on a peer page is hostile and may change at any time. Each
 * peer word is loaded exactly once per use, then validated. Our own cursors are
 * kept in the private rbt_ring and never read back after init. Payload bytes
 * are copied out once, before the slot is released.
 *
 * Threading: an rbt_ring is used by one thread at a time.
 *
 * Kernel contract relied on here (syscall 0x10B0, op in RDI):
 *   - WAIT must not sleep through a NOTIFY or disconnect that happens between
 *     the caller's last recheck and the sleep (latch it).
 *   - A ticket names one immutable grant and is never reissued with another
 *     length: CONSUME carries no capacity, so the PEEK result bounds the copy.
 */
#ifndef RBT_RING_H
#define RBT_RING_H

#include <stddef.h>
#include <stdint.h>

#if !defined(__x86_64__)
#error "rbt_ring.h requires x86-64"
#endif

#define RBT_RING_PAGE_SIZE     4096U
#define RBT_RING_PAGES         35U
#define RBT_RING_BYTES         ((size_t)RBT_RING_PAGES * RBT_RING_PAGE_SIZE)
#define RBT_RING_SLOTS         16U
#define RBT_RING_MAX_DATA      4080U
/* Largest grant this endpoint may send from its own memory. */
#define RBT_RING_MAX_GRANT     ((size_t)4U * 1024U * 1024U)
/* Largest grant it may receive: a kernel-driven peer sends frozen buffers. */
#define RBT_RING_MAX_RECV_GRANT ((size_t)16U * 1024U * 1024U)

/* Fixed address of the ring mapping in a worker process. */
#define RBT_RING_WORKER_BASE   0x803e000000ULL

#define RBT_RING_PAGE_OWN      0U
#define RBT_RING_PAGE_PEER     1U
#define RBT_RING_PAGE_STATUS   2U
#define RBT_RING_PAGE_TX       3U
#define RBT_RING_PAGE_RX       19U

#define RBT_RING_OFF_HEAD      0U
#define RBT_RING_OFF_TAIL      64U
#define RBT_RING_OFF_WAITING   128U

/* Kernel status page. */
#define RBT_RING_OFF_LANE      4U

#define RBT_RING_SLOT_TAG      0U
#define RBT_RING_SLOT_LEN      4U
#define RBT_RING_SLOT_TICKET   8U
#define RBT_RING_SLOT_RESERVED 12U
#define RBT_RING_SLOT_DATA     16U

/* Event bits for rbt_ring_wait and the waiting mask. */
#define RBT_RING_READ          1
#define RBT_RING_WRITE         2

/* Errors are returned negated. */
#define RBT_RING_EAGAIN        11 /* ring full / empty */
#define RBT_RING_ENOMEM        12
#define RBT_RING_EINVAL        22 /* bad argument, or pointer into the transport */
#define RBT_RING_EPIPE         32 /* closed or disconnected */
#define RBT_RING_EPROTO        71 /* peer broke the protocol; sticky, close it */
#define RBT_RING_EMSGSIZE      90 /* too long, or receive buffer too small */
#define RBT_RING_EHASCAP       95 /* message has a sidecar: use recv_cap */

#define RBT_RING_SYSCALL       0x10B0L
#define RBT_RING_OP_WAIT       1L
#define RBT_RING_OP_NOTIFY     2L
#define RBT_RING_OP_CLOSE      3L
#define RBT_RING_OP_GRANT      4L
#define RBT_RING_OP_CONSUME    5L
#define RBT_RING_OP_PEEK       6L
#define RBT_RING_OP_CANCEL     7L

_Static_assert(RBT_RING_PAGE_TX + RBT_RING_SLOTS == RBT_RING_PAGE_RX, "tx slot pages");
_Static_assert(RBT_RING_PAGE_RX + RBT_RING_SLOTS == RBT_RING_PAGES, "rx slot pages");
_Static_assert(RBT_RING_SLOT_DATA + RBT_RING_MAX_DATA == RBT_RING_PAGE_SIZE, "slot size");
_Static_assert(RBT_RING_MAX_RECV_GRANT >= RBT_RING_MAX_GRANT, "every sent grant is receivable");
_Static_assert((RBT_RING_SLOTS & (RBT_RING_SLOTS - 1U)) == 0U, "slot count power of two");

/* Endpoint state. Private memory only: never place it in shared pages. */
typedef struct rbt_ring {
    uint8_t *base;      /* NULL when init rejected its arguments */
    uint32_t tx_head;   /* authoritative own head */
    uint32_t tx_tail;   /* last validated peer tail */
    uint32_t rx_tail;   /* authoritative own tail */
    uint32_t rx_head;   /* last validated peer head */
    int32_t  error;     /* sticky negative error, or 0 */
    int32_t  closed;    /* closed locally: the mapping is no longer touched */
} rbt_ring;

typedef struct rbt_ring_msg {
    uint32_t tag;
    uint32_t len;
    uint32_t ticket;
    const uint8_t *data; /* still peer-writable */
} rbt_ring_msg;

/* ---- The only raw syscall instruction ---- */

#if defined(__clang__)
#define RBT_RING_SYSCALL_FN static __attribute__((noinline, unused))
#else
/* noclone keeps gcc from emitting constprop/isra copies of the instruction. */
#define RBT_RING_SYSCALL_FN static __attribute__((noinline, noclone, unused))
#endif

RBT_RING_SYSCALL_FN int64_t rbt_pal_ring_syscall(int64_t op, uint64_t a1, uint64_t a2) {
    int64_t ret;
    __asm__ volatile(
        "syscall"
        : "=a"(ret)
        : "a"((int64_t)RBT_RING_SYSCALL), "D"(op), "S"(a1), "d"(a2)
        : "rcx", "r11", "memory", "cc");
    return ret;
}

/* ---- Internal helpers ---- */

static inline uint32_t *rbt_ring_word(const rbt_ring *r, uint32_t page, uint32_t off) {
    return (uint32_t *)(void *)(r->base + (size_t)page * RBT_RING_PAGE_SIZE + off);
}

static inline uint32_t rbt_ring_load(const uint32_t *p) {
    return __atomic_load_n(p, __ATOMIC_ACQUIRE);
}

static inline void rbt_ring_store(uint32_t *p, uint32_t v) {
    __atomic_store_n(p, v, __ATOMIC_RELEASE);
}

static inline void rbt_ring_mfence(void) {
    __asm__ volatile("mfence" : : : "memory");
}

/* One pass over the source; never lowered to a libc memcpy call. */
static inline void rbt_ring_copy(void *dst, const void *src, size_t n) {
    __asm__ volatile("rep movsb" : "+D"(dst), "+S"(src), "+c"(n) : : "memory");
}

/* Precondition: neither range wraps the address space. */
static inline int rbt_ring_overlap(uintptr_t a, size_t an, uintptr_t b, size_t bn) {
    return (a - b) < bn || (b - a) < an;
}

/* A caller buffer must be private: outside the transport and the ring state.
 * (A second mapping of the same frames cannot be detected from ring 3.) */
static inline int rbt_ring_private(const rbt_ring *r, const void *p, size_t n) {
    uintptr_t a = (uintptr_t)p;
    if (n == 0) return 1;
    if (p == NULL || n - 1U > UINTPTR_MAX - a) return 0;
    return !rbt_ring_overlap(a, n, (uintptr_t)r->base, RBT_RING_BYTES)
        && !rbt_ring_overlap(a, n, (uintptr_t)r, sizeof(*r));
}

static inline int rbt_ring_usable(const rbt_ring *r) {
    if (r->base == NULL) return -RBT_RING_EINVAL;
    if (r->closed) return -RBT_RING_EPIPE;
    return r->error;
}

static inline int rbt_ring_fatal(rbt_ring *r) {
    r->error = -RBT_RING_EPROTO;
    return r->error;
}

static inline int rbt_ring_disconnected(const rbt_ring *r) {
    return rbt_ring_load(rbt_ring_word(r, RBT_RING_PAGE_STATUS, 0)) != 0;
}

/* Peer head may only advance, and never more than 16 past our tail. */
static inline int rbt_ring_refresh_rx(rbt_ring *r) {
    uint32_t head = rbt_ring_load(rbt_ring_word(r, RBT_RING_PAGE_PEER, RBT_RING_OFF_HEAD));
    uint32_t avail = head - r->rx_tail;
    if (avail > RBT_RING_SLOTS || avail < r->rx_head - r->rx_tail) return rbt_ring_fatal(r);
    r->rx_head = head;
    return 0;
}

/* Peer tail may only advance, and never past our head: in-flight only shrinks. */
static inline int rbt_ring_refresh_tx(rbt_ring *r) {
    uint32_t tail = rbt_ring_load(rbt_ring_word(r, RBT_RING_PAGE_PEER, RBT_RING_OFF_TAIL));
    if (r->tx_head - tail > r->tx_head - r->tx_tail) return rbt_ring_fatal(r);
    r->tx_tail = tail;
    return 0;
}

/* Publish an own cursor, then wake the peer if it advertised a wait. The mfence
 * pairs with the one in rbt_ring_wait (store cursor/load mask versus store
 * mask/load cursor). */
static inline void rbt_ring_publish(rbt_ring *r, uint32_t off, uint32_t cursor) {
    rbt_ring_store(rbt_ring_word(r, RBT_RING_PAGE_OWN, off), cursor);
    rbt_ring_mfence();
    if (rbt_ring_load(rbt_ring_word(r, RBT_RING_PAGE_PEER, RBT_RING_OFF_WAITING)) != 0) {
        int64_t rc = rbt_pal_ring_syscall(RBT_RING_OP_NOTIFY, 0, 0);
        /* This message is already published, so report a lost wakeup on the
         * next call. Disconnect is reported through the status page. */
        if (rc < 0 && rc != -RBT_RING_EPIPE) r->error = (int32_t)rc;
    }
}

/* 0 when a tx slot is free, else a negative error. */
static inline int rbt_ring_tx_ready(rbt_ring *r) {
    if (rbt_ring_disconnected(r)) return -RBT_RING_EPIPE;
    if (r->tx_head - r->tx_tail >= RBT_RING_SLOTS) {
        int rc = rbt_ring_refresh_tx(r);
        if (rc < 0) return rc;
        if (r->tx_head - r->tx_tail >= RBT_RING_SLOTS) return -RBT_RING_EAGAIN;
    }
    return 0;
}

static inline void rbt_ring_tx_commit(
    rbt_ring *r, uint32_t tag, const void *data, uint32_t len, uint32_t ticket) {
    uint32_t page = RBT_RING_PAGE_TX + (r->tx_head & (RBT_RING_SLOTS - 1U));
    rbt_ring_store(rbt_ring_word(r, page, RBT_RING_SLOT_TAG), tag);
    rbt_ring_store(rbt_ring_word(r, page, RBT_RING_SLOT_LEN), len);
    rbt_ring_store(rbt_ring_word(r, page, RBT_RING_SLOT_TICKET), ticket);
    rbt_ring_store(rbt_ring_word(r, page, RBT_RING_SLOT_RESERVED), 0);
    if (len != 0) rbt_ring_copy(rbt_ring_word(r, page, RBT_RING_SLOT_DATA), data, len);
    r->tx_head++;
    rbt_ring_publish(r, RBT_RING_OFF_HEAD, r->tx_head);
}

/* Snapshot and validate the next rx header without consuming it. */
static inline int rbt_ring_rx_peek(rbt_ring *r, rbt_ring_msg *m) {
    if (r->rx_head == r->rx_tail) {
        /* Status before head: once disconnect is seen, the head is final, so
         * messages published before the disconnect are always drained. */
        int gone = rbt_ring_disconnected(r);
        int rc = rbt_ring_refresh_rx(r);
        if (rc < 0) return rc;
        if (r->rx_head == r->rx_tail) return gone ? -RBT_RING_EPIPE : -RBT_RING_EAGAIN;
    }
    uint32_t page = RBT_RING_PAGE_RX + (r->rx_tail & (RBT_RING_SLOTS - 1U));
    m->tag = rbt_ring_load(rbt_ring_word(r, page, RBT_RING_SLOT_TAG));
    m->len = rbt_ring_load(rbt_ring_word(r, page, RBT_RING_SLOT_LEN));
    m->ticket = rbt_ring_load(rbt_ring_word(r, page, RBT_RING_SLOT_TICKET));
    m->data = (const uint8_t *)rbt_ring_word(r, page, RBT_RING_SLOT_DATA);
    if (m->len > RBT_RING_MAX_DATA
        || rbt_ring_load(rbt_ring_word(r, page, RBT_RING_SLOT_RESERVED)) != 0)
        return rbt_ring_fatal(r);
    return 0;
}

static inline void rbt_ring_rx_release(rbt_ring *r) {
    r->rx_tail++;
    rbt_ring_publish(r, RBT_RING_OFF_TAIL, r->rx_tail);
}

/* Ready event mask, 0 when nothing is ready, or a negative error. */
static inline int rbt_ring_poll_events(rbt_ring *r, int events) {
    int gone = rbt_ring_disconnected(r); /* before the head: see rx_peek */
    int ready = 0;
    if (events & RBT_RING_READ) {
        if (r->rx_head == r->rx_tail) {
            int rc = rbt_ring_refresh_rx(r);
            if (rc < 0) return rc;
        }
        if (r->rx_head != r->rx_tail) ready |= RBT_RING_READ;
    }
    if ((events & RBT_RING_WRITE) && !gone) {
        if (r->tx_head - r->tx_tail >= RBT_RING_SLOTS) {
            int rc = rbt_ring_refresh_tx(r);
            if (rc < 0) return rc;
        }
        if (r->tx_head - r->tx_tail < RBT_RING_SLOTS) ready |= RBT_RING_WRITE;
    }
    if (ready) return ready;
    return gone ? -RBT_RING_EPIPE : 0;
}

/* ---- Public API ---- */

/* Attach to a page-aligned 35-page mapping. Own cursors resume from the own
 * control page (zero in a fresh ring), which only this endpoint can write.
 * Failure is reported by every later call: -22 for a bad base, -71 when the
 * peer cursors are already impossible. */
static inline void rbt_ring_init(rbt_ring *r, void *base) {
    uintptr_t b = (uintptr_t)base;
    r->base = NULL;
    r->tx_head = r->tx_tail = r->rx_tail = r->rx_head = 0;
    r->error = 0;
    r->closed = 0;
    if (b == 0 || (b & (RBT_RING_PAGE_SIZE - 1U)) != 0
        || b > UINTPTR_MAX - RBT_RING_BYTES
        || rbt_ring_overlap((uintptr_t)r, sizeof(*r), b, RBT_RING_BYTES))
        return;
    r->base = (uint8_t *)base;
    r->tx_head = rbt_ring_load(rbt_ring_word(r, RBT_RING_PAGE_OWN, RBT_RING_OFF_HEAD));
    r->rx_tail = rbt_ring_load(rbt_ring_word(r, RBT_RING_PAGE_OWN, RBT_RING_OFF_TAIL));
    rbt_ring_store(rbt_ring_word(r, RBT_RING_PAGE_OWN, RBT_RING_OFF_WAITING), 0);
    /* Widest legal starting point; the refreshes then narrow or reject it. */
    r->tx_tail = r->tx_head - RBT_RING_SLOTS;
    r->rx_head = r->rx_tail;
    if (rbt_ring_refresh_tx(r) == 0) (void)rbt_ring_refresh_rx(r);
}

/* Lane assigned by the kernel. Trusted: the status page is not writable by
 * either endpoint. Requires a successfully initialized ring that has not been
 * closed locally, since every uint32 is a possible lane and none means error. */
static inline uint32_t rbt_ring_lane(const rbt_ring *r) {
    return rbt_ring_load(rbt_ring_word(r, RBT_RING_PAGE_STATUS, RBT_RING_OFF_LANE));
}

/* Queue one message. Returns len, or -11 full, -32, -71, -22, -90. */
static inline int64_t rbt_ring_send(rbt_ring *r, uint32_t tag, const void *data, size_t len) {
    int rc = rbt_ring_usable(r);
    if (rc < 0) return rc;
    if (len > RBT_RING_MAX_DATA) return -RBT_RING_EMSGSIZE;
    if (!rbt_ring_private(r, data, len)) return -RBT_RING_EINVAL;
    rc = rbt_ring_tx_ready(r);
    if (rc < 0) return rc;
    rbt_ring_tx_commit(r, tag, data, (uint32_t)len, 0);
    return (int64_t)len;
}

/* Take one message. Returns its length (0 is a valid message), or a negative
 * error. After -90 (cap too small) or -95 (has a sidecar) the message stays
 * queued. */
static inline int64_t rbt_ring_recv(rbt_ring *r, uint32_t *tag, void *data, size_t cap) {
    rbt_ring_msg m;
    int rc = rbt_ring_usable(r);
    if (rc < 0) return rc;
    if (!rbt_ring_private(r, tag, sizeof(*tag))
        || !rbt_ring_private(r, data, cap < RBT_RING_MAX_DATA ? cap : RBT_RING_MAX_DATA))
        return -RBT_RING_EINVAL;
    rc = rbt_ring_rx_peek(r, &m);
    if (rc < 0) return rc;
    if (m.ticket != 0) return -RBT_RING_EHASCAP;
    if (m.len > cap) return -RBT_RING_EMSGSIZE;
    if (m.len != 0) rbt_ring_copy(data, m.data, m.len);
    *tag = m.tag;
    rbt_ring_rx_release(r);
    return (int64_t)m.len;
}

/* Queue a message plus an immutable kernel-held snapshot of `grant`
 * (1 byte .. 4 MiB of private memory). Returns len or a negative error; on
 * error nothing was published and no ticket is left behind. */
static inline int64_t rbt_ring_send_cap(
    rbt_ring *r, uint32_t tag, const void *data, size_t len,
    const void *grant, size_t grant_len) {
    int rc = rbt_ring_usable(r);
    if (rc < 0) return rc;
    if (len > RBT_RING_MAX_DATA || grant_len > RBT_RING_MAX_GRANT) return -RBT_RING_EMSGSIZE;
    if (grant_len == 0 || !rbt_ring_private(r, data, len)
        || !rbt_ring_private(r, grant, grant_len))
        return -RBT_RING_EINVAL;
    rc = rbt_ring_tx_ready(r);
    if (rc < 0) return rc;
    int64_t ticket = rbt_pal_ring_syscall(
        RBT_RING_OP_GRANT, (uint64_t)(uintptr_t)grant, (uint64_t)grant_len);
    if (ticket < 0) return ticket;
    if (ticket == 0 || ticket > (int64_t)UINT32_MAX) return rbt_ring_fatal(r);
    /* The slot stays free (we are the only producer), but the peer may have
     * gone away while the kernel copied the grant. */
    if (rbt_ring_disconnected(r)) {
        (void)rbt_pal_ring_syscall(RBT_RING_OP_CANCEL, (uint64_t)ticket, 0);
        return -RBT_RING_EPIPE;
    }
    rbt_ring_tx_commit(r, tag, data, (uint32_t)len, (uint32_t)ticket);
    return (int64_t)len;
}

/* Sidecar failures the caller may retry or handle; anything else means the
 * peer named a ticket it does not own. */
static inline int64_t rbt_ring_ticket_error(rbt_ring *r, int64_t rc) {
    if (rc == -RBT_RING_EAGAIN || rc == -RBT_RING_ENOMEM || rc == -RBT_RING_EPIPE) return rc;
    return rbt_ring_fatal(r);
}

/* Take one message with or without a sidecar. Returns the message length;
 * *grant_len is the number of grant bytes stored (0 = no sidecar), at most
 * RBT_RING_MAX_RECV_GRANT, which is more than this side may send. On -90 the
 * message stays queued, and a nonzero *grant_len is the grant capacity needed.
 * On other errors the output buffers are unspecified. */
static inline int64_t rbt_ring_recv_cap(
    rbt_ring *r, uint32_t *tag, void *data, size_t cap,
    void *grant, size_t grant_cap, size_t *grant_len) {
    rbt_ring_msg m;
    int64_t need = 0;
    int rc = rbt_ring_usable(r);
    if (rc < 0) return rc;
    if (!rbt_ring_private(r, tag, sizeof(*tag))
        || !rbt_ring_private(r, grant_len, sizeof(*grant_len))
        || !rbt_ring_private(r, data, cap < RBT_RING_MAX_DATA ? cap : RBT_RING_MAX_DATA)
        || !rbt_ring_private(r, grant,
                             grant_cap < RBT_RING_MAX_RECV_GRANT ? grant_cap : RBT_RING_MAX_RECV_GRANT))
        return -RBT_RING_EINVAL;
    *grant_len = 0;
    rc = rbt_ring_rx_peek(r, &m);
    if (rc < 0) return rc;
    if (m.len > cap) return -RBT_RING_EMSGSIZE;
    if (m.ticket != 0) {
        need = rbt_pal_ring_syscall(RBT_RING_OP_PEEK, m.ticket, 0);
        if (need < 0) return rbt_ring_ticket_error(r, need);
        if (need == 0 || need > (int64_t)RBT_RING_MAX_RECV_GRANT) return rbt_ring_fatal(r);
        if ((size_t)need > grant_cap) {
            *grant_len = (size_t)need;
            return -RBT_RING_EMSGSIZE;
        }
        int64_t got = rbt_pal_ring_syscall(
            RBT_RING_OP_CONSUME, m.ticket, (uint64_t)(uintptr_t)grant);
        if (got < 0) return rbt_ring_ticket_error(r, got);
        if (got != need) return rbt_ring_fatal(r);
    }
    if (m.len != 0) rbt_ring_copy(data, m.data, m.len);
    *tag = m.tag;
    *grant_len = (size_t)need;
    rbt_ring_rx_release(r);
    return (int64_t)m.len;
}

/* Block until one of `events` is ready. Returns the ready subset (> 0) or a
 * negative error. Pending messages stay readable after a disconnect. Enters the
 * kernel only when nothing is ready. */
static inline int rbt_ring_wait(rbt_ring *r, int events) {
    int rc = rbt_ring_usable(r);
    if (rc < 0) return rc;
    if (events == 0 || (events & ~(RBT_RING_READ | RBT_RING_WRITE)) != 0)
        return -RBT_RING_EINVAL;
    uint32_t *waiting = rbt_ring_word(r, RBT_RING_PAGE_OWN, RBT_RING_OFF_WAITING);
    rc = rbt_ring_poll_events(r, events);
    while (rc == 0) {
        int64_t sys = 0;
        rbt_ring_store(waiting, (uint32_t)events);
        rbt_ring_mfence();
        rc = rbt_ring_poll_events(r, events);
        if (rc == 0) sys = rbt_pal_ring_syscall(RBT_RING_OP_WAIT, (uint64_t)events, 0);
        rbt_ring_store(waiting, 0);
        if (rc == 0) rc = rbt_ring_poll_events(r, events);
        if (rc == 0 && sys < 0) rc = (int)sys;
    }
    return rc;
}

/* Close this endpoint. Idempotent; the mapping is not touched afterwards. */
static inline int rbt_ring_close(rbt_ring *r) {
    if (r->base == NULL) return -RBT_RING_EINVAL;
    if (r->closed) return 0;
    r->closed = 1;
    int64_t rc = rbt_pal_ring_syscall(RBT_RING_OP_CLOSE, 0, 0);
    return rc < 0 ? (int)rc : 0;
}

#endif /* RBT_RING_H */
