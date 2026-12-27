#define _POSIX_C_SOURCE 200809L
#include <stdint.h>
#include <stddef.h>
#include <stdlib.h>
#include "../dotnet-pal/rbt_pal.h"

extern void rbt_musl_ring3_bind(void);
extern int rbt_musl_bridge_mempipe_fd(void);

#define RBT_WORKER_POLL_READABLE 1U
#define RBT_WORKER_POLL_WRITABLE 2U
#define RBT_WORKER_POLL_CLOSED   4U
#define RBT_WORKER_CHAN_DEFAULT  6ULL
#define RBT_WORKER_POLL_NS       UINT64_MAX /* until ready or closed */

static inline uint64_t worker_save_fs8(void) {
    uint64_t v = 0ULL;
    __asm__ volatile("movq %%fs:8, %0" : "=r"(v) : : "memory");
    return v;
}

static inline int worker_restore_fs8_read_err(uint64_t saved) {
    int32_t e = 0;
    __asm__ volatile("movl %%fs:8, %0" : "=r"(e) : : "memory");
    __asm__ volatile("movq %0, %%fs:8" : : "r"(saved) : "memory");
    return (e > 0) ? (int)e : RBT_EPERM;
}

static inline void worker_restore_fs8(uint64_t saved) {
    __asm__ volatile("movq %0, %%fs:8" : : "r"(saved) : "memory");
}

static int worker_chan_probe(uint64_t chan_cap) {
    uint64_t saved = worker_save_fs8();
    int64_t rc = rbt_pal_chan_poll(chan_cap, 0U, 0ULL);
    worker_restore_fs8(saved);
    return (rc >= 0) ? 1 : 0;
}

int64_t rbt_worker_chan_recv_cap(
    uint64_t chan_cap,
    uint32_t *out_tag,
    void *buf,
    size_t cap,
    int64_t *out_shm_handle)
{
    if (out_shm_handle != NULL) {
        *out_shm_handle = 0;
    }
    for (;;) {
        uint64_t saved = worker_save_fs8();
        int64_t rc = rbt_pal_chan_recv_cap(chan_cap, out_tag, buf, cap, out_shm_handle);
        if (rc >= 0) {
            worker_restore_fs8(saved);
            return rc;
        }
        int err = worker_restore_fs8_read_err(saved);
        if (err != RBT_EAGAIN) {
            return -(int64_t)err;
        }
        saved = worker_save_fs8();
        int64_t prc = rbt_pal_chan_poll(
            chan_cap,
            RBT_WORKER_POLL_READABLE | RBT_WORKER_POLL_CLOSED,
            RBT_WORKER_POLL_NS);
        if (prc < 0) {
            int perr = worker_restore_fs8_read_err(saved);
            return -(int64_t)perr;
        }
        worker_restore_fs8(saved);
        if ((prc & (int64_t)RBT_WORKER_POLL_CLOSED) != 0 &&
            (prc & (int64_t)RBT_WORKER_POLL_READABLE) == 0) {
            return -(int64_t)RBT_EPERM;
        }
    }
}

int64_t rbt_worker_chan_send_cap(
    uint64_t chan_cap,
    uint32_t tag,
    const void *buf,
    size_t len,
    int64_t shm_handle,
    uint32_t flags)
{
    for (;;) {
        uint64_t saved = worker_save_fs8();
        int64_t rc = rbt_pal_chan_send_cap(chan_cap, tag, buf, len, shm_handle, flags);
        if (rc >= 0) {
            worker_restore_fs8(saved);
            return rc;
        }
        int err = worker_restore_fs8_read_err(saved);
        if (err != RBT_EAGAIN) {
            return -(int64_t)err;
        }
        saved = worker_save_fs8();
        int64_t prc = rbt_pal_chan_poll(
            chan_cap,
            RBT_WORKER_POLL_WRITABLE | RBT_WORKER_POLL_CLOSED,
            RBT_WORKER_POLL_NS);
        if (prc < 0) {
            int perr = worker_restore_fs8_read_err(saved);
            return -(int64_t)perr;
        }
        worker_restore_fs8(saved);
        if ((prc & (int64_t)RBT_WORKER_POLL_CLOSED) != 0) {
            return -(int64_t)RBT_EPERM;
        }
    }
}

int64_t rbt_worker_shm_create(size_t page_count, uint32_t rights_mask) {
    uint64_t saved = worker_save_fs8();
    int64_t h = rbt_pal_shm_create(page_count, rights_mask);
    if (h < 0) {
        int err = worker_restore_fs8_read_err(saved);
        return -(int64_t)err;
    }
    worker_restore_fs8(saved);
    return h;
}

int rbt_worker_shm_map(
    int64_t shm_handle,
    size_t offset_pages,
    size_t page_count,
    uint32_t prot,
    uint64_t *out_va)
{
    uint64_t saved = worker_save_fs8();
    int rc = rbt_pal_shm_map(shm_handle, 0ULL, offset_pages, page_count, prot, out_va);
    if (rc < 0) {
        int err = worker_restore_fs8_read_err(saved);
        return -err;
    }
    worker_restore_fs8(saved);
    return 0;
}

int rbt_worker_shm_unmap(uint64_t va) {
    uint64_t saved = worker_save_fs8();
    int rc = rbt_pal_shm_unmap((void *)(uintptr_t)va);
    if (rc < 0) {
        int err = worker_restore_fs8_read_err(saved);
        return -err;
    }
    worker_restore_fs8(saved);
    return 0;
}

int rbt_worker_shm_close(int64_t shm_handle) {
    uint64_t saved = worker_save_fs8();
    int rc = rbt_pal_shm_close(shm_handle);
    if (rc < 0) {
        int err = worker_restore_fs8_read_err(saved);
        return -err;
    }
    worker_restore_fs8(saved);
    return 0;
}

void _init(void) {
    rbt_musl_ring3_bind();
    (void)setenv("DOTNET_gcServer", "0", 1);
    if (worker_chan_probe(RBT_WORKER_CHAN_DEFAULT)) {
        (void)setenv("RBT_OSCHAN_CAP", "6", 1);
    } else if (rbt_musl_bridge_mempipe_fd() == 1024) {
        (void)setenv("RBT_MEMPIPE_FD", "1024", 1);
    }
}
