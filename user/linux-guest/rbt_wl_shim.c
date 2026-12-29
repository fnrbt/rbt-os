/*
 * rbt_wl_shim.c — Minimal AF_UNIX <-> AF_VSOCK (or --host-unix) Wayland
 * transport shim for the rbt-os Linux guest.
 *
 * Pure dumb transport: zero compositor / window-manager policy inside the guest.
 * Forwards raw Wayland wire bytes as RBT_WL_FRAME_WIRE and mirrors wl_shm pool
 * lifecycle + dirty/chunked (<= 64 KiB) pixel bytes as RBT_WL_FRAME_SHM_*.
 */

#define _GNU_SOURCE

#include "rbt_vsock_proto.h"

#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <poll.h>
#include <signal.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <unistd.h>
#include <linux/vm_sockets.h>

#define RBT_WL_MAX_PENDING_FDS  32u
#define RBT_WL_MAX_SURFACES     64u
#define RBT_WL_MAX_BUFFERS      256u
#define RBT_WL_MAX_SHADOW_BYTES (16u * 1024u * 1024u)
#define RBT_WL_WIRE_BUF_CAP     (1024u * 1024u)
#define RBT_WL_IO_BUF_SIZE      (64u * 1024u)

/* Wayland protocol opcodes (wayland.xml) */
#define WL_DISPLAY_ID                 1u
#define WL_DISPLAY_OP_SYNC            0u
#define WL_DISPLAY_OP_GET_REGISTRY    1u

#define WL_REGISTRY_OP_BIND           0u

#define WL_COMPOSITOR_OP_CREATE_SURF  0u

#define WL_SURFACE_OP_DESTROY         0u
#define WL_SURFACE_OP_COMMIT          6u

#define WL_SHM_OP_CREATE_POOL         0u

#define WL_SHM_POOL_OP_CREATE_BUFFER  0u
#define WL_SHM_POOL_OP_DESTROY        1u
#define WL_SHM_POOL_OP_RESIZE         2u

#define WL_SEAT_OP_GET_KEYBOARD       1u

#define WL_KEYBOARD_EV_KEYMAP         0u
#define WL_KEYBOARD_EV_KEY            3u
#define WL_KEYBOARD_EV_MODIFIERS      4u
#define WL_KEYBOARD_KEYMAP_FORMAT_XKB_V1 1u

static const char RBT_WL_XKB_KEYMAP[] =
    "xkb_keymap{\n"
    "xkb_keycodes\"evdev\"{minimum=8;maximum=255;"
    "<ESC>=9;<AE01>=10;<AE02>=11;<AE03>=12;<AE04>=13;<AE05>=14;"
    "<AE06>=15;<AE07>=16;<AE08>=17;<AE09>=18;<AE10>=19;<AE11>=20;"
    "<AE12>=21;<BKSP>=22;<TAB>=23;<AD01>=24;<AD02>=25;<AD03>=26;"
    "<AD04>=27;<AD05>=28;<AD06>=29;<AD07>=30;<AD08>=31;<AD09>=32;"
    "<AD10>=33;<AD11>=34;<AD12>=35;<RTRN>=36;<LCTL>=37;<AC01>=38;"
    "<AC02>=39;<AC03>=40;<AC04>=41;<AC05>=42;<AC06>=43;<AC07>=44;"
    "<AC08>=45;<AC09>=46;<AC10>=47;<AC11>=48;<TLDE>=49;<LFSH>=50;"
    "<BKSL>=51;<AB01>=52;<AB02>=53;<AB03>=54;<AB04>=55;<AB05>=56;"
    "<AB06>=57;<AB07>=58;<AB08>=59;<AB09>=60;<AB10>=61;<RTSH>=62;"
    "<LALT>=64;<SPCE>=65;<RCTL>=105;<RALT>=108;<HOME>=110;<UP>=111;"
    "<PGUP>=112;<LEFT>=113;<RGHT>=114;<END>=115;<DOWN>=116;"
    "<PGDN>=117;<DELE>=119;};\n"
    "xkb_types\"complete\"{"
    "type\"ONE_LEVEL\"{modifiers=none;level_name[Level1]=\"Any\";};"
    "type\"TWO_LEVEL\"{modifiers=Shift;map[Shift]=Level2;"
    "level_name[Level1]=\"Base\";level_name[Level2]=\"Shift\";};"
    "type\"ALPHABETIC\"{modifiers=Shift+Lock;map[Shift]=Level2;"
    "map[Lock]=Level2;level_name[Level1]=\"Base\";"
    "level_name[Level2]=\"Caps\";};};\n"
    "xkb_compatibility\"complete\"{"
    "interpret Shift_L{action=SetMods(modifiers=Shift);};"
    "interpret Shift_R{action=SetMods(modifiers=Shift);};"
    "interpret Control_L{action=SetMods(modifiers=Control);};"
    "interpret Control_R{action=SetMods(modifiers=Control);};"
    "interpret Alt_L{action=SetMods(modifiers=Mod1);};"
    "interpret Alt_R{action=SetMods(modifiers=Mod1);};};\n"
    "xkb_symbols\"us\"{name[group1]=\"English (US)\";"
    "key.type[Group1]=\"TWO_LEVEL\";"
    "key<ESC>{type=\"ONE_LEVEL\",[Escape]};"
    "key<AE01>{[1,exclam]};key<AE02>{[2,at]};key<AE03>{[3,numbersign]};"
    "key<AE04>{[4,dollar]};key<AE05>{[5,percent]};key<AE06>{[6,asciicircum]};"
    "key<AE07>{[7,ampersand]};key<AE08>{[8,asterisk]};key<AE09>{[9,parenleft]};"
    "key<AE10>{[0,parenright]};key<AE11>{[minus,underscore]};"
    "key<AE12>{[equal,plus]};key<BKSP>{type=\"ONE_LEVEL\",[BackSpace]};"
    "key<TAB>{type=\"ONE_LEVEL\",[Tab]};"
    "key<AD01>{[q,Q]};key<AD02>{[w,W]};key<AD03>{[e,E]};key<AD04>{[r,R]};"
    "key<AD05>{[t,T]};key<AD06>{[y,Y]};key<AD07>{[u,U]};key<AD08>{[i,I]};"
    "key<AD09>{[o,O]};key<AD10>{[p,P]};key<AD11>{[bracketleft,braceleft]};"
    "key<AD12>{[bracketright,braceright]};key<RTRN>{type=\"ONE_LEVEL\",[Return]};"
    "key<LCTL>{type=\"ONE_LEVEL\",[Control_L]};"
    "key<AC01>{[a,A]};key<AC02>{[s,S]};key<AC03>{[d,D]};key<AC04>{[f,F]};"
    "key<AC05>{[g,G]};key<AC06>{[h,H]};key<AC07>{[j,J]};key<AC08>{[k,K]};"
    "key<AC09>{[l,L]};key<AC10>{[semicolon,colon]};"
    "key<AC11>{[apostrophe,quotedbl]};key<TLDE>{[grave,asciitilde]};"
    "key<LFSH>{type=\"ONE_LEVEL\",[Shift_L]};key<BKSL>{[backslash,bar]};"
    "key<AB01>{[z,Z]};key<AB02>{[x,X]};key<AB03>{[c,C]};key<AB04>{[v,V]};"
    "key<AB05>{[b,B]};key<AB06>{[n,N]};key<AB07>{[m,M]};"
    "key<AB08>{[comma,less]};key<AB09>{[period,greater]};"
    "key<AB10>{[slash,question]};key<RTSH>{type=\"ONE_LEVEL\",[Shift_R]};"
    "key<LALT>{type=\"ONE_LEVEL\",[Alt_L]};key<SPCE>{type=\"ONE_LEVEL\",[space]};"
    "key<RCTL>{type=\"ONE_LEVEL\",[Control_R]};"
    "key<RALT>{type=\"ONE_LEVEL\",[Alt_R]};"
    "key<HOME>{type=\"ONE_LEVEL\",[Home]};key<UP>{type=\"ONE_LEVEL\",[Up]};"
    "key<PGUP>{type=\"ONE_LEVEL\",[Prior]};key<LEFT>{type=\"ONE_LEVEL\",[Left]};"
    "key<RGHT>{type=\"ONE_LEVEL\",[Right]};key<END>{type=\"ONE_LEVEL\",[End]};"
    "key<DOWN>{type=\"ONE_LEVEL\",[Down]};key<PGDN>{type=\"ONE_LEVEL\",[Next]};"
    "key<DELE>{type=\"ONE_LEVEL\",[Delete]};"
    "modifier_map Shift{<LFSH>,<RTSH>};"
    "modifier_map Control{<LCTL>,<RCTL>};"
    "modifier_map Mod1{<LALT>,<RALT>};};\n"
    "};\n";

typedef struct rbt_wl_pool {
    bool     active;
    bool     is_pipe;
    bool     has_synced;
    bool     destroy_pending;
    size_t   buffers;
    uint32_t pool_id;
    uint32_t size;
    int      fd;
    uint8_t *shadow;       /* last transmitted contents (NULL if > max shadow) */
    uint32_t shadow_len;
    uint8_t *pipe_buf;     /* accumulated bytes for FIFO backing fds */
    uint32_t pipe_filled;
} rbt_wl_pool_t;

typedef struct rbt_wl_conn {
    int            client_fd;
    int            host_fd;
    bool           send_close_on_destroy;
    uint32_t       registry_id;
    uint32_t       compositor_id;
    uint32_t       shm_id;
    uint32_t       seat_id;
    uint32_t       keyboard_id;
    uint32_t       mods_depressed;
    uint32_t       surfaces[RBT_WL_MAX_SURFACES];
    size_t         surface_count;
    rbt_wl_pool_t  pools[RBT_WL_MAX_POOLS];
    struct {
        uint32_t id;
        rbt_wl_pool_t *pool;
    } buffers[RBT_WL_MAX_BUFFERS];
    size_t buffer_count;
    int            pending_fds[RBT_WL_MAX_PENDING_FDS];
    size_t         pending_head;
    size_t         pending_count;
    uint8_t       *wire_buf;
    size_t         wire_len;
    size_t         wire_cap;
#ifdef RBT_WL_PASTE
    struct rbt_wl_paste *paste; /* NULL unless this connection opted in */
#endif
} rbt_wl_conn_t;

/* ---------- Low-level I/O helpers ---------- */

static int rbt_wl_write_all(int fd, const void *buf, size_t len) {
    const uint8_t *p = (const uint8_t *)buf;
    size_t off = 0;
    while (off < len) {
        ssize_t n = send(fd, p + off, len - off, MSG_NOSIGNAL);
        if (n < 0) {
            if (errno == EINTR) {
                continue;
            }
            if (errno == ENOTSOCK) {
                n = write(fd, p + off, len - off);
                if (n < 0) {
                    if (errno == EINTR) {
                        continue;
                    }
                    return -1;
                }
            } else {
                return -1;
            }
        }
        if (n == 0) {
            return -1;
        }
        off += (size_t)n;
    }
    return 0;
}

static int rbt_wl_read_exact(int fd, void *buf, size_t len) {
    uint8_t *p = (uint8_t *)buf;
    size_t off = 0;
    while (off < len) {
        ssize_t n = read(fd, p + off, len - off);
        if (n < 0) {
            if (errno == EINTR) {
                continue;
            }
            return -1;
        }
        if (n == 0) {
            return -1; /* EOF */
        }
        off += (size_t)n;
    }
    return 0;
}

static int rbt_wl_send_frame(int host_fd, uint16_t frame_type,
                             const void *payload, uint32_t payload_len) {
    uint8_t hdr_bytes[RBT_WL_HEADER_SIZE];
    rbt_wl_header_t hdr;
    hdr.magic = RBT_WL_MAGIC;
    hdr.frame_type = frame_type;
    hdr.flags = 0u;
    hdr.payload_len = payload_len;
    if (rbt_wl_encode_header(hdr_bytes, &hdr) != RBT_PROTO_OK) {
        return -1;
    }
    if (rbt_wl_write_all(host_fd, hdr_bytes, sizeof(hdr_bytes)) != 0) {
        return -1;
    }
    if (payload_len > 0u && payload != NULL) {
        if (rbt_wl_write_all(host_fd, payload, payload_len) != 0) {
            return -1;
        }
    }
    return 0;
}

static int rbt_wl_send_shm_data_chunk(int host_fd, uint32_t pool_id,
                                      uint32_t offset, const uint8_t *data,
                                      uint32_t length) {
    uint8_t hdr_bytes[RBT_WL_HEADER_SIZE];
    uint8_t data_hdr[RBT_WL_SHM_DATA_HDR_SIZE];
    rbt_wl_header_t hdr;
    uint32_t payload_len;

    if (length == 0u || length > RBT_WL_SHM_CHUNK_SIZE) {
        return -1;
    }
    if (rbt_wl_encode_shm_data_hdr(data_hdr, pool_id, offset, length) != RBT_PROTO_OK) {
        return -1;
    }
    payload_len = RBT_WL_SHM_DATA_HDR_SIZE + length;
    hdr.magic = RBT_WL_MAGIC;
    hdr.frame_type = RBT_WL_FRAME_SHM_DATA;
    hdr.flags = 0u;
    hdr.payload_len = payload_len;
    if (rbt_wl_encode_header(hdr_bytes, &hdr) != RBT_PROTO_OK) {
        return -1;
    }
    if (rbt_wl_write_all(host_fd, hdr_bytes, sizeof(hdr_bytes)) != 0) {
        return -1;
    }
    if (rbt_wl_write_all(host_fd, data_hdr, sizeof(data_hdr)) != 0) {
        return -1;
    }
    if (rbt_wl_write_all(host_fd, data, length) != 0) {
        return -1;
    }
    return 0;
}

/* ---------- Pending SCM_RIGHTS fd queue ---------- */

static int rbt_wl_push_fd(rbt_wl_conn_t *c, int fd) {
    size_t idx;
    if (c->pending_count >= RBT_WL_MAX_PENDING_FDS) {
        close(fd);
        return -1;
    }
    idx = (c->pending_head + c->pending_count) % RBT_WL_MAX_PENDING_FDS;
    c->pending_fds[idx] = fd;
    c->pending_count++;
    return 0;
}

static int rbt_wl_pop_fd(rbt_wl_conn_t *c) {
    int fd;
    if (c->pending_count == 0u) {
        return -1;
    }
    fd = c->pending_fds[c->pending_head];
    c->pending_fds[c->pending_head] = -1;
    c->pending_head = (c->pending_head + 1u) % RBT_WL_MAX_PENDING_FDS;
    c->pending_count--;
    return fd;
}

#ifdef RBT_WL_PASTE
#include "rbt_wl_paste.h" /* uses the static helpers above */
#endif

/* ---------- Pool management ---------- */

static rbt_wl_pool_t *rbt_wl_find_pool(rbt_wl_conn_t *c, uint32_t pool_id) {
    size_t i;
    if (pool_id == 0u) {
        return NULL;
    }
    for (i = 0; i < RBT_WL_MAX_POOLS; i++) {
        if (c->pools[i].active && c->pools[i].pool_id == pool_id) {
            return &c->pools[i];
        }
    }
    return NULL;
}

static rbt_wl_pool_t *rbt_wl_alloc_pool_slot(rbt_wl_conn_t *c) {
    size_t i;
    for (i = 0; i < RBT_WL_MAX_POOLS; i++) {
        if (!c->pools[i].active) {
            return &c->pools[i];
        }
    }
    return NULL;
}

static void rbt_wl_free_pool(rbt_wl_pool_t *p) {
    if (!p->active) {
        return;
    }
    if (p->fd >= 0) {
        close(p->fd);
        p->fd = -1;
    }
    free(p->shadow);
    p->shadow = NULL;
    p->shadow_len = 0u;
    free(p->pipe_buf);
    p->pipe_buf = NULL;
    p->pipe_filled = 0u;
    p->pool_id = 0u;
    p->size = 0u;
    p->is_pipe = false;
    p->has_synced = false;
    p->destroy_pending = false;
    p->buffers = 0;
    p->active = false;
}

static void rbt_wl_drain_pipe_pool(rbt_wl_pool_t *p) {
    if (!p->is_pipe || p->fd < 0 || !p->pipe_buf) {
        return;
    }
    while (p->pipe_filled < p->size) {
        ssize_t n = read(p->fd, p->pipe_buf + p->pipe_filled,
                         p->size - p->pipe_filled);
        if (n > 0) {
            p->pipe_filled += (uint32_t)n;
            continue;
        }
        if (n < 0 && errno == EINTR) {
            continue;
        }
        break; /* EAGAIN / EWOULDBLOCK / EOF */
    }
}

static ssize_t rbt_wl_pread_pool(rbt_wl_pool_t *p, uint8_t *dst,
                                 uint32_t offset, uint32_t want) {
    if (p->is_pipe) {
        uint32_t avail;
        rbt_wl_drain_pipe_pool(p);
        if (offset >= p->pipe_filled) {
            return 0;
        }
        avail = p->pipe_filled - offset;
        if (avail > want) {
            avail = want;
        }
        memcpy(dst, p->pipe_buf + offset, avail);
        return (ssize_t)avail;
    } else {
        uint32_t got = 0u;
        while (got < want) {
            ssize_t n = pread(p->fd, dst + got, want - got,
                              (off_t)offset + (off_t)got);
            if (n < 0) {
                if (errno == EINTR) {
                    continue;
                }
                return -1;
            }
            if (n == 0) {
                break;
            }
            got += (uint32_t)n;
        }
        return (ssize_t)got;
    }
}

int rbt_wl_shim_flush_pool(rbt_wl_conn_t *c, uint32_t pool_id,
                           uint32_t offset, uint32_t length) {
    rbt_wl_pool_t *p;
    uint8_t *chunk;
    uint32_t end;
    uint32_t pos;
    int rc = 0;

    if (!c) {
        return -1;
    }
    p = rbt_wl_find_pool(c, pool_id);
    if (!p) {
        return -1;
    }
    if ((uint64_t)offset + (uint64_t)length > (uint64_t)p->size) {
        return -1;
    }
    if (length == 0u) {
        return 0;
    }
    chunk = (uint8_t *)malloc(RBT_WL_SHM_CHUNK_SIZE);
    if (!chunk) {
        return -1;
    }

    end = offset + length;
    for (pos = offset; pos < end; ) {
        uint32_t want = end - pos;
        ssize_t got;
        if (want > RBT_WL_SHM_CHUNK_SIZE) {
            want = RBT_WL_SHM_CHUNK_SIZE;
        }
        got = rbt_wl_pread_pool(p, chunk, pos, want);
        if (got < 0) {
            rc = -1;
            break;
        }
        if (got == 0) {
            pos += want;
            continue;
        }
        if (p->shadow && (uint64_t)pos + (uint64_t)got <= (uint64_t)p->shadow_len) {
            /* Emit only if bytes changed relative to shadow copy. */
            bool dirty = (memcmp(p->shadow + pos, chunk, (size_t)got) != 0);
            if (dirty) {
                if (rbt_wl_send_shm_data_chunk(c->host_fd, p->pool_id, pos,
                                               chunk, (uint32_t)got) != 0) {
                    rc = -1;
                    break;
                }
                memcpy(p->shadow + pos, chunk, (size_t)got);
            }
        } else {
            if (rbt_wl_send_shm_data_chunk(c->host_fd, p->pool_id, pos,
                                           chunk, (uint32_t)got) != 0) {
                rc = -1;
                break;
            }
        }
        pos += want;
    }

    p->has_synced = true;
    free(chunk);
    return rc;
}

static int rbt_wl_flush_all_pools(rbt_wl_conn_t *c) {
    size_t i;
    for (i = 0; i < RBT_WL_MAX_POOLS; i++) {
        if (c->pools[i].active) {
            if (rbt_wl_shim_flush_pool(c, c->pools[i].pool_id, 0u,
                                       c->pools[i].size) != 0) {
                return -1;
            }
        }
    }
    return 0;
}

static int rbt_wl_track_surface(rbt_wl_conn_t *c, uint32_t surf_id) {
    size_t i;
    if (surf_id == 0u) {
        return -1;
    }
    for (i = 0; i < c->surface_count; i++) {
        if (c->surfaces[i] == surf_id) {
            return 0;
        }
    }
    if (c->surface_count >= RBT_WL_MAX_SURFACES) {
        return -1;
    }
    c->surfaces[c->surface_count++] = surf_id;
    return 0;
}

static bool rbt_wl_is_surface(const rbt_wl_conn_t *c, uint32_t obj_id) {
    size_t i;
    for (i = 0; i < c->surface_count; i++) {
        if (c->surfaces[i] == obj_id) {
            return true;
        }
    }
    return false;
}

static void rbt_wl_untrack_surface(rbt_wl_conn_t *c, uint32_t obj_id) {
    size_t i;
    for (i = 0; i < c->surface_count; i++) {
        if (c->surfaces[i] == obj_id) {
            c->surfaces[i] = c->surfaces[c->surface_count - 1u];
            c->surface_count--;
            return;
        }
    }
}

/* ---------- Wayland wire message inspection ---------- */

static int rbt_wl_handle_create_pool(rbt_wl_conn_t *c, const uint8_t *msg,
                                     uint32_t msg_size) {
    uint32_t pool_id;
    int32_t raw_size;
    uint32_t size;
    int fd;
    struct stat st;
    rbt_wl_pool_t *slot;
    uint8_t payload[RBT_WL_SHM_CREATE_SIZE];

    if (msg_size != 16u) {
        return -1;
    }
    pool_id = rbt_get_le32(msg + 8);
    raw_size = (int32_t)rbt_get_le32(msg + 12);
    if (pool_id == 0u || raw_size <= 0) {
        return -1;
    }
    size = (uint32_t)raw_size;
    if (size > RBT_WL_MAX_POOL_SIZE) {
        return -1;
    }

    fd = rbt_wl_pop_fd(c);
    if (fd < 0) {
        return -1;
    }

    if (rbt_wl_find_pool(c, pool_id) != NULL) {
        close(fd);
        return -1;
    }
    slot = rbt_wl_alloc_pool_slot(c);
    if (!slot) {
        close(fd);
        return -1;
    }
    if (fstat(fd, &st) != 0) {
        close(fd);
        return -1;
    }

    memset(slot, 0, sizeof(*slot));
    slot->active = true;
    slot->pool_id = pool_id;
    slot->size = size;
    slot->fd = fd;
    slot->is_pipe = S_ISFIFO(st.st_mode);

    if (slot->is_pipe) {
        int fl = fcntl(fd, F_GETFL, 0);
        if (fl >= 0) {
            (void)fcntl(fd, F_SETFL, fl | O_NONBLOCK);
        }
        if (size <= RBT_WL_MAX_SHADOW_BYTES) {
            slot->pipe_buf = (uint8_t *)calloc(1u, size);
            if (!slot->pipe_buf) {
                rbt_wl_free_pool(slot);
                return -1;
            }
        } else {
            rbt_wl_free_pool(slot);
            return -1;
        }
    }

    if (size <= RBT_WL_MAX_SHADOW_BYTES) {
        slot->shadow = (uint8_t *)calloc(1u, size);
        if (!slot->shadow) {
            rbt_wl_free_pool(slot);
            return -1;
        }
        slot->shadow_len = size;
    }

    if (rbt_wl_encode_shm_create(payload, pool_id, size) != RBT_PROTO_OK) {
        rbt_wl_free_pool(slot);
        return -1;
    }
    if (rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_SHM_CREATE,
                          payload, sizeof(payload)) != 0) {
        rbt_wl_free_pool(slot);
        return -1;
    }
    /* Send any initial non-zero/available bytes in <= 64 KiB chunks. */
    if (rbt_wl_shim_flush_pool(c, pool_id, 0u, size) != 0) {
        return -1;
    }
    /* Forward raw Wayland wire message after SHM setup. */
    return rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_WIRE, msg, msg_size);
}

static int rbt_wl_handle_pool_resize(rbt_wl_conn_t *c, rbt_wl_pool_t *p,
                                     const uint8_t *msg, uint32_t msg_size) {
    int32_t raw_new;
    uint32_t new_size;
    uint8_t payload[RBT_WL_SHM_RESIZE_SIZE];

    if (msg_size != 12u) {
        return -1;
    }
    raw_new = (int32_t)rbt_get_le32(msg + 8);
    if (raw_new <= 0) {
        return -1;
    }
    new_size = (uint32_t)raw_new;
    if (new_size < p->size || new_size > RBT_WL_MAX_POOL_SIZE) {
        return -1;
    }

    if (p->is_pipe) {
        if (new_size > RBT_WL_MAX_SHADOW_BYTES) {
            return -1;
        }
        uint8_t *nb = (uint8_t *)realloc(p->pipe_buf, new_size);
        if (!nb) {
            return -1;
        }
        if (new_size > p->size) {
            memset(nb + p->size, 0, new_size - p->size);
        }
        p->pipe_buf = nb;
    }

    if (new_size <= RBT_WL_MAX_SHADOW_BYTES) {
        uint8_t *ns = (uint8_t *)realloc(p->shadow, new_size);
        if (!ns) {
            return -1;
        }
        if (new_size > p->shadow_len) {
            memset(ns + p->shadow_len, 0, new_size - p->shadow_len);
        }
        p->shadow = ns;
        p->shadow_len = new_size;
    } else if (p->shadow) {
        free(p->shadow);
        p->shadow = NULL;
        p->shadow_len = 0u;
    }

    if (rbt_wl_encode_shm_resize(payload, p->pool_id, new_size) != RBT_PROTO_OK) {
        return -1;
    }
    if (rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_SHM_RESIZE,
                          payload, sizeof(payload)) != 0) {
        return -1;
    }
    p->size = new_size;
    if (rbt_wl_shim_flush_pool(c, p->pool_id, 0u, p->size) != 0) {
        return -1;
    }
    return rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_WIRE, msg, msg_size);
}

static int rbt_wl_handle_pool_create_buffer(rbt_wl_conn_t *c, rbt_wl_pool_t *p,
                                            const uint8_t *msg,
                                            uint32_t msg_size) {
    int32_t offset;
    int32_t width;
    int32_t height;
    int32_t stride;
    uint64_t span;
    uint64_t end;

    if (msg_size != 32u || c->buffer_count == RBT_WL_MAX_BUFFERS) {
        return -1;
    }
    offset = (int32_t)rbt_get_le32(msg + 12);
    width = (int32_t)rbt_get_le32(msg + 16);
    height = (int32_t)rbt_get_le32(msg + 20);
    stride = (int32_t)rbt_get_le32(msg + 24);
    if (offset < 0 || width <= 0 || height <= 0 || stride <= 0) {
        return -1;
    }
    span = (uint64_t)(uint32_t)height * (uint64_t)(uint32_t)stride;
    end = (uint64_t)(uint32_t)offset + span;
    if (end > (uint64_t)p->size) {
        return -1;
    }
    if (rbt_wl_shim_flush_pool(c, p->pool_id, (uint32_t)offset,
                               (uint32_t)span) != 0) {
        return -1;
    }
    c->buffers[c->buffer_count].id = rbt_get_le32(msg + 8);
    c->buffers[c->buffer_count++].pool = p;
    p->buffers++;
    return rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_WIRE, msg, msg_size);
}

/* wl_buffer retains the mapping even after wl_shm_pool.destroy. Defer the
 * wire destroy too, so delete_id cannot recycle this RWL1 pool identifier
 * while commits still need to mirror changes from its fd. */
static int rbt_wl_destroy_pool(rbt_wl_conn_t *c, rbt_wl_pool_t *p) {
    uint8_t payload[RBT_WL_SHM_CLOSE_SIZE];
    uint32_t pool_id = p->pool_id;
    uint8_t msg[8];
    rbt_put_le32(msg, pool_id);
    rbt_put_le32(msg + 4, (8u << 16) | WL_SHM_POOL_OP_DESTROY);
    if (rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_WIRE, msg, sizeof(msg)) != 0) {
        return -1;
    }
    if (rbt_wl_encode_shm_close(payload, pool_id) != RBT_PROTO_OK) {
        return -1;
    }
    rbt_wl_free_pool(p);
    return rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_SHM_CLOSE,
                             payload, sizeof(payload));
}

static void rbt_wl_inspect_registry_bind(rbt_wl_conn_t *c, const uint8_t *msg,
                                         uint32_t msg_size) {
    /* wl_registry.bind(uint name, string interface, uint version, uint new_id) */
    uint32_t slen;
    uint32_t padded;
    size_t pos;
    const char *iface;
    uint32_t new_id;

    if (msg_size < 16u) {
        return;
    }
    slen = rbt_get_le32(msg + 12);
    if (slen == 0u || slen > 256u) {
        return;
    }
    padded = (slen + 3u) & ~3u;
    pos = 16u + (size_t)padded;
    if (pos + 8u != (size_t)msg_size) {
        return;
    }
    iface = (const char *)(msg + 16);
    if (iface[slen - 1u] != '\0') {
        return;
    }
    new_id = rbt_get_le32(msg + pos + 4u);
    if (new_id == 0u) {
        return;
    }
    if (strcmp(iface, "wl_shm") == 0) {
        c->shm_id = new_id;
    } else if (strcmp(iface, "wl_compositor") == 0) {
        c->compositor_id = new_id;
    } else if (strcmp(iface, "wl_seat") == 0) {
        c->seat_id = new_id;
    }
}

static int rbt_wl_send_xkb_keymap(int client_fd, uint32_t kbd_id) {
    size_t km_size = sizeof(RBT_WL_XKB_KEYMAP); /* includes trailing NUL */
    size_t off = 0u;
    int fd = memfd_create("rbt-xkb-keymap", MFD_CLOEXEC);
    uint8_t ev[16];
    struct iovec iov;
    struct msghdr msg;
    union {
        char buf[CMSG_SPACE(sizeof(int))];
        struct cmsghdr align;
    } ctrl;
    struct cmsghdr *cm;
    ssize_t sent;

    if (fd < 0) {
        char tmpl[] = "/tmp/rbt-xkb-XXXXXX";
        fd = mkstemp(tmpl);
        if (fd < 0) {
            return -1;
        }
        (void)unlink(tmpl);
    }
    while (off < km_size) {
        ssize_t n = write(fd, RBT_WL_XKB_KEYMAP + off, km_size - off);
        if (n < 0) {
            if (errno == EINTR) {
                continue;
            }
            close(fd);
            return -1;
        }
        off += (size_t)n;
    }
    if (lseek(fd, 0, SEEK_SET) < 0) {
        close(fd);
        return -1;
    }

    rbt_put_le32(ev + 0, kbd_id);
    rbt_put_le32(ev + 4, (16u << 16) | WL_KEYBOARD_EV_KEYMAP);
    rbt_put_le32(ev + 8, WL_KEYBOARD_KEYMAP_FORMAT_XKB_V1);
    rbt_put_le32(ev + 12, (uint32_t)km_size);

    memset(&iov, 0, sizeof(iov));
    iov.iov_base = ev;
    iov.iov_len = sizeof(ev);
    memset(&ctrl, 0, sizeof(ctrl));
    memset(&msg, 0, sizeof(msg));
    msg.msg_iov = &iov;
    msg.msg_iovlen = 1;
    msg.msg_control = ctrl.buf;
    msg.msg_controllen = sizeof(ctrl.buf);
    cm = CMSG_FIRSTHDR(&msg);
    cm->cmsg_level = SOL_SOCKET;
    cm->cmsg_type = SCM_RIGHTS;
    cm->cmsg_len = CMSG_LEN(sizeof(int));
    memcpy(CMSG_DATA(cm), &fd, sizeof(int));

    sent = sendmsg(client_fd, &msg, MSG_NOSIGNAL);
    close(fd);
    if (sent < 0 && errno != ENOTSOCK) {
        return -1;
    }
    return 0;
}

static int rbt_wl_process_message(rbt_wl_conn_t *c, const uint8_t *msg,
                                  uint32_t msg_size) {
    uint32_t obj_id = rbt_get_le32(msg + 0);
    uint32_t size_op = rbt_get_le32(msg + 4);
    uint16_t opcode = (uint16_t)(size_op & 0xFFFFu);
    rbt_wl_pool_t *pool;

#ifdef RBT_WL_PASTE
    if (c->paste) {
        int rc = rbt_wl_paste_client(c, msg, msg_size);
        if (rc != 0) {
            return rc < 0 ? -1 : 0;
        }
    }
#endif

    if (obj_id == WL_DISPLAY_ID) {
        if (opcode == WL_DISPLAY_OP_GET_REGISTRY && msg_size == 12u) {
            c->registry_id = rbt_get_le32(msg + 8);
        } else if (opcode == WL_DISPLAY_OP_SYNC) {
            if (rbt_wl_flush_all_pools(c) != 0) {
                return -1;
            }
        }
        return rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_WIRE, msg, msg_size);
    }

    if (c->registry_id != 0u && obj_id == c->registry_id &&
        opcode == WL_REGISTRY_OP_BIND) {
        rbt_wl_inspect_registry_bind(c, msg, msg_size);
        return rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_WIRE, msg, msg_size);
    }

    if (c->seat_id != 0u && obj_id == c->seat_id &&
        opcode == WL_SEAT_OP_GET_KEYBOARD && msg_size == 12u) {
        uint32_t kbd_id = rbt_get_le32(msg + 8);
        c->keyboard_id = kbd_id;
        c->mods_depressed = 0u;
        if (rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_WIRE, msg, msg_size) != 0) {
            return -1;
        }
        (void)rbt_wl_send_xkb_keymap(c->client_fd, kbd_id);
        return 0;
    }

    if (c->compositor_id != 0u && obj_id == c->compositor_id &&
        opcode == WL_COMPOSITOR_OP_CREATE_SURF && msg_size == 12u) {
        (void)rbt_wl_track_surface(c, rbt_get_le32(msg + 8));
        return rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_WIRE, msg, msg_size);
    }

    if (rbt_wl_is_surface(c, obj_id)) {
        if (opcode == WL_SURFACE_OP_COMMIT) {
            if (rbt_wl_flush_all_pools(c) != 0) {
                return -1;
            }
        } else if (opcode == WL_SURFACE_OP_DESTROY) {
            rbt_wl_untrack_surface(c, obj_id);
        }
        return rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_WIRE, msg, msg_size);
    }

    if (c->shm_id != 0u && obj_id == c->shm_id &&
        opcode == WL_SHM_OP_CREATE_POOL) {
        return rbt_wl_handle_create_pool(c, msg, msg_size);
    }

    pool = rbt_wl_find_pool(c, obj_id);
    if (pool != NULL) {
        if (pool->destroy_pending) return -1;
        if (opcode == WL_SHM_POOL_OP_CREATE_BUFFER) {
            return rbt_wl_handle_pool_create_buffer(c, pool, msg, msg_size);
        }
        if (opcode == WL_SHM_POOL_OP_DESTROY) {
            if (msg_size != 8u) return -1;
            pool->destroy_pending = true;
            return pool->buffers ? 0 : rbt_wl_destroy_pool(c, pool);
        }
        if (opcode == WL_SHM_POOL_OP_RESIZE) {
            return rbt_wl_handle_pool_resize(c, pool, msg, msg_size);
        }
    }
    if (opcode == 0u && msg_size == 8u) { /* wl_buffer.destroy */
        for (size_t i = 0; i < c->buffer_count; i++) {
            if (c->buffers[i].id != obj_id) continue;
            pool = c->buffers[i].pool;
            c->buffers[i] = c->buffers[--c->buffer_count];
            pool->buffers--;
            if (rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_WIRE, msg, msg_size)) return -1;
            return !pool->buffers && pool->destroy_pending ? rbt_wl_destroy_pool(c, pool) : 0;
        }
    }

    return rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_WIRE, msg, msg_size);
}

/* ---------- Connection lifecycle ---------- */

int rbt_wl_conn_init(rbt_wl_conn_t *c, int client_fd, int host_fd) {
    size_t i;
    if (!c || client_fd < 0 || host_fd < 0) {
        return -1;
    }
    memset(c, 0, sizeof(*c));
    c->client_fd = client_fd;
    c->host_fd = host_fd;
    c->send_close_on_destroy = true;
    for (i = 0; i < RBT_WL_MAX_PENDING_FDS; i++) {
        c->pending_fds[i] = -1;
    }
    for (i = 0; i < RBT_WL_MAX_POOLS; i++) {
        c->pools[i].fd = -1;
    }
    c->wire_cap = RBT_WL_IO_BUF_SIZE;
    c->wire_buf = (uint8_t *)malloc(c->wire_cap);
    if (!c->wire_buf) {
        return -1;
    }
#ifdef RBT_WL_PASTE
    c->paste = rbt_wl_paste_new();
#endif
    return 0;
}

void rbt_wl_conn_destroy(rbt_wl_conn_t *c) {
    size_t i;
    if (!c) {
        return;
    }
#ifdef RBT_WL_PASTE
    rbt_wl_paste_free(c->paste);
    c->paste = NULL;
#endif
    for (i = 0; i < RBT_WL_MAX_POOLS; i++) {
        if (c->pools[i].active) {
            if (c->send_close_on_destroy && c->host_fd >= 0) {
                uint8_t payload[RBT_WL_SHM_CLOSE_SIZE];
                if (rbt_wl_encode_shm_close(payload, c->pools[i].pool_id) == RBT_PROTO_OK) {
                    (void)rbt_wl_send_frame(c->host_fd, RBT_WL_FRAME_SHM_CLOSE,
                                            payload, sizeof(payload));
                }
            }
            rbt_wl_free_pool(&c->pools[i]);
        }
    }
    while (c->pending_count > 0u) {
        int fd = rbt_wl_pop_fd(c);
        if (fd >= 0) {
            close(fd);
        }
    }
    free(c->wire_buf);
    c->wire_buf = NULL;
    c->wire_len = 0u;
    c->wire_cap = 0u;
}

rbt_wl_conn_t *rbt_wl_conn_new(int client_fd, int host_fd) {
    rbt_wl_conn_t *c = (rbt_wl_conn_t *)malloc(sizeof(*c));
    if (!c) {
        return NULL;
    }
    if (rbt_wl_conn_init(c, client_fd, host_fd) != 0) {
        free(c);
        return NULL;
    }
    return c;
}

void rbt_wl_conn_free(rbt_wl_conn_t *c) {
    if (!c) {
        return;
    }
    rbt_wl_conn_destroy(c);
    free(c);
}

static int rbt_wl_append_wire(rbt_wl_conn_t *c, const uint8_t *data, size_t n) {
    size_t needed;
    size_t new_cap;
    uint8_t *nb;
    if (n == 0u) {
        return 0;
    }
    if (n > RBT_WL_WIRE_BUF_CAP || c->wire_len > RBT_WL_WIRE_BUF_CAP - n) {
        return -1;
    }
    needed = c->wire_len + n;
    if (needed > c->wire_cap) {
        new_cap = c->wire_cap;
        while (new_cap < needed) {
            new_cap *= 2u;
        }
        if (new_cap > RBT_WL_WIRE_BUF_CAP) {
            new_cap = RBT_WL_WIRE_BUF_CAP;
        }
        nb = (uint8_t *)realloc(c->wire_buf, new_cap);
        if (!nb) {
            return -1;
        }
        c->wire_buf = nb;
        c->wire_cap = new_cap;
    }
    memcpy(c->wire_buf + c->wire_len, data, n);
    c->wire_len += n;
    return 0;
}

static int rbt_wl_drain_wire_messages(rbt_wl_conn_t *c) {
    size_t off = 0u;
    while (c->wire_len - off >= 8u) {
        uint32_t size_op = rbt_get_le32(c->wire_buf + off + 4u);
        uint32_t msg_size = size_op >> 16;
        if (msg_size < 8u || (msg_size & 3u) != 0u) {
            return -1;
        }
        if (c->wire_len - off < msg_size) {
            break;
        }
        if (rbt_wl_process_message(c, c->wire_buf + off, msg_size) != 0) {
            return -1;
        }
        off += msg_size;
    }
    if (off > 0u) {
        size_t rem = c->wire_len - off;
        if (rem > 0u) {
            memmove(c->wire_buf, c->wire_buf + off, rem);
        }
        c->wire_len = rem;
    }
    return 0;
}

int rbt_wl_handle_client_readable(rbt_wl_conn_t *c) {
    uint8_t buf[RBT_WL_IO_BUF_SIZE];
    union {
        struct cmsghdr cm;
        char control[CMSG_SPACE(sizeof(int) * 16)];
    } cmsg_buf;
    struct iovec iov;
    struct msghdr msg;
    struct cmsghdr *cm;
    ssize_t n;

    iov.iov_base = buf;
    iov.iov_len = sizeof(buf);
    memset(&msg, 0, sizeof(msg));
    memset(&cmsg_buf, 0, sizeof(cmsg_buf));
    msg.msg_iov = &iov;
    msg.msg_iovlen = 1;
    msg.msg_control = cmsg_buf.control;
    msg.msg_controllen = sizeof(cmsg_buf.control);

    n = recvmsg(c->client_fd, &msg, MSG_CMSG_CLOEXEC);
    if (n < 0) {
        if (errno == EINTR || errno == EAGAIN || errno == EWOULDBLOCK) {
            return 0;
        }
        return -1;
    }
    if (n == 0) {
        return 1; /* client closed */
    }

    for (cm = CMSG_FIRSTHDR(&msg); cm != NULL; cm = CMSG_NXTHDR(&msg, cm)) {
        if (cm->cmsg_level == SOL_SOCKET && cm->cmsg_type == SCM_RIGHTS) {
            size_t data_len = cm->cmsg_len - CMSG_LEN(0);
            size_t fd_count = data_len / sizeof(int);
            size_t i;
            for (i = 0; i < fd_count; i++) {
                int rfd;
                memcpy(&rfd, CMSG_DATA(cm) + i * sizeof(int), sizeof(int));
                if (rbt_wl_push_fd(c, rfd) != 0) {
                    return -1;
                }
            }
        }
    }
    if ((msg.msg_flags & MSG_CTRUNC) != 0) {
        return -1;
    }

    if (rbt_wl_append_wire(c, buf, (size_t)n) != 0) {
        return -1;
    }
    return rbt_wl_drain_wire_messages(c);
}

int rbt_wl_handle_host_readable(rbt_wl_conn_t *c) {
    uint8_t hdr_bytes[RBT_WL_HEADER_SIZE];
    rbt_wl_header_t hdr;
    uint8_t *payload = NULL;

    if (rbt_wl_read_exact(c->host_fd, hdr_bytes, sizeof(hdr_bytes)) != 0) {
        return 1; /* EOF or error */
    }
    if (rbt_wl_decode_header(hdr_bytes, &hdr) != RBT_PROTO_OK) {
        return -1;
    }
    if (hdr.frame_type != RBT_WL_FRAME_WIRE) {
        /* Host-to-guest direction only forwards raw Wayland events. */
        return -1;
    }
    if (hdr.payload_len > 0u) {
        payload = (uint8_t *)malloc(hdr.payload_len);
        if (!payload) {
            return -1;
        }
        if (rbt_wl_read_exact(c->host_fd, payload, hdr.payload_len) != 0) {
            free(payload);
            return -1;
        }
#ifdef RBT_WL_PASTE
        if (c->paste) {
            int rc = rbt_wl_paste_forward_host(c, payload, hdr.payload_len);
            free(payload);
            return rc;
        }
#endif
        if (rbt_wl_write_all(c->client_fd, payload, hdr.payload_len) != 0) {
            free(payload);
            return -1;
        }
        if (c->keyboard_id != 0u) {
            size_t pos = 0u;
            while (pos + 8u <= (size_t)hdr.payload_len) {
                uint32_t obj_id = rbt_get_le32(payload + pos);
                uint32_t size_op = rbt_get_le32(payload + pos + 4u);
                uint32_t sz = size_op >> 16;
                uint16_t op = (uint16_t)(size_op & 0xFFFFu);
                if (sz < 8u || (sz & 3u) != 0u || pos + sz > (size_t)hdr.payload_len) {
                    break;
                }
                if (obj_id == c->keyboard_id && op == WL_KEYBOARD_EV_KEY && sz == 24u) {
                    uint32_t serial = rbt_get_le32(payload + pos + 8u);
                    uint32_t key = rbt_get_le32(payload + pos + 16u);
                    uint32_t state = rbt_get_le32(payload + pos + 20u);
                    uint32_t bit = 0u;
                    if (key == 42u || key == 54u) {
                        bit = 0x01u; /* Shift */
                    } else if (key == 29u || key == 97u) {
                        bit = 0x04u; /* Control */
                    } else if (key == 56u || key == 100u) {
                        bit = 0x08u; /* Mod1/Alt */
                    }
                    if (bit != 0u) {
                        uint8_t mod_ev[28];
                        if (state != 0u) {
                            c->mods_depressed |= bit;
                        } else {
                            c->mods_depressed &= ~bit;
                        }
                        rbt_put_le32(mod_ev + 0, c->keyboard_id);
                        rbt_put_le32(mod_ev + 4, (28u << 16) | WL_KEYBOARD_EV_MODIFIERS);
                        rbt_put_le32(mod_ev + 8, serial);
                        rbt_put_le32(mod_ev + 12, c->mods_depressed);
                        rbt_put_le32(mod_ev + 16, 0u);
                        rbt_put_le32(mod_ev + 20, 0u);
                        rbt_put_le32(mod_ev + 24, 0u);
                        if (rbt_wl_write_all(c->client_fd, mod_ev, sizeof(mod_ev)) != 0) {
                            free(payload);
                            return -1;
                        }
                    }
                }
                pos += sz;
            }
        }
        free(payload);
    }
    return 0;
}

int rbt_wl_conn_run(rbt_wl_conn_t *c) {
#ifdef RBT_WL_PASTE
    struct pollfd pfds[2u + RBT_WL_PASTE_NFDS];
#else
    struct pollfd pfds[2];
#endif
    if (!c) {
        return -1;
    }
    for (;;) {
        int pr;
        pfds[0].fd = c->client_fd;
        pfds[0].events = POLLIN;
        pfds[0].revents = 0;
        pfds[1].fd = c->host_fd;
        pfds[1].events = POLLIN;
        pfds[1].revents = 0;

#ifdef RBT_WL_PASTE
        pr = c->paste ? poll(pfds, 2u + RBT_WL_PASTE_NFDS,
                             rbt_wl_paste_poll(c->paste, pfds + 2))
                      : poll(pfds, 2, -1);
#else
        pr = poll(pfds, 2, -1);
#endif
        if (pr < 0) {
            if (errno == EINTR) {
                continue;
            }
            return -1;
        }
        if ((pfds[0].revents & (POLLIN | POLLHUP | POLLERR)) != 0) {
            int rc = rbt_wl_handle_client_readable(c);
            if (rc > 0) {
                return 0;
            }
            if (rc < 0) {
                return -1;
            }
        }
        if ((pfds[1].revents & (POLLIN | POLLHUP | POLLERR)) != 0) {
            int rc = rbt_wl_handle_host_readable(c);
            if (rc > 0) {
                c->send_close_on_destroy = false;
                return 0;
            }
            if (rc < 0) {
                c->send_close_on_destroy = false;
                return -1;
            }
        }
#ifdef RBT_WL_PASTE
        if (c->paste) {
            rbt_wl_paste_service(c);
        }
#endif
    }
}

/* ---------- Socket setup helpers ---------- */

#ifndef RBT_NO_MAIN
static int rbt_wl_connect_host_unix(const char *path) {
    struct sockaddr_un sun;
    int fd;
    if (!path || strlen(path) >= sizeof(sun.sun_path)) {
        return -1;
    }
    fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) {
        return -1;
    }
    memset(&sun, 0, sizeof(sun));
    sun.sun_family = AF_UNIX;
    memcpy(sun.sun_path, path, strlen(path) + 1u);
    if (connect(fd, (struct sockaddr *)&sun, sizeof(sun)) != 0) {
        close(fd);
        return -1;
    }
    return fd;
}

static int rbt_wl_connect_host_vsock(uint32_t cid, uint32_t port) {
    struct sockaddr_vm svm;
    int fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) {
        return -1;
    }
    memset(&svm, 0, sizeof(svm));
    svm.svm_family = AF_VSOCK;
    svm.svm_cid = cid;
    svm.svm_port = port;
    if (connect(fd, (struct sockaddr *)&svm, sizeof(svm)) != 0) {
        close(fd);
        return -1;
    }
    return fd;
}

static int rbt_wl_listen_unix(const char *path, bool replace) {
    struct sockaddr_un sun;
    int fd;
    if (!path || strlen(path) >= sizeof(sun.sun_path)) {
        return -1;
    }
    if (replace) {
        (void)unlink(path);
    }
    fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) {
        return -1;
    }
    memset(&sun, 0, sizeof(sun));
    sun.sun_family = AF_UNIX;
    memcpy(sun.sun_path, path, strlen(path) + 1u);
    if (bind(fd, (struct sockaddr *)&sun, sizeof(sun)) != 0) {
        close(fd);
        return -1;
    }
    if (chmod(path, 0600) != 0) {
        close(fd);
        (void)unlink(path);
        return -1;
    }
    if (listen(fd, 8) != 0) {
        close(fd);
        (void)unlink(path);
        return -1;
    }
    return fd;
}

static int parse_u32(const char *s, uint32_t *out) {
    char *end = NULL;
    unsigned long v;
    if (!s || *s == '\0' || *s == '-') {
        return -1;
    }
    errno = 0;
    v = strtoul(s, &end, 10);
    if (errno != 0 || !end || *end != '\0' || v > UINT32_MAX) {
        return -1;
    }
    *out = (uint32_t)v;
    return 0;
}

int main(int argc, char **argv) {
    const char *listen_path = "/tmp/wayland-rbt-0";
    const char *host_unix = NULL;
    uint32_t vsock_cid = RBT_VSOCK_CID_HOST;
    uint32_t vsock_port = RBT_WL_VSOCK_PORT;
    bool once = false;
    bool notify = false;
    int listen_fd;
    int i;

    for (i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--listen") == 0 && i + 1 < argc) {
            listen_path = argv[++i];
        } else if (strcmp(argv[i], "--host-unix") == 0 && i + 1 < argc) {
            host_unix = argv[++i];
        } else if (strcmp(argv[i], "--vsock-cid") == 0 && i + 1 < argc) {
            if (parse_u32(argv[++i], &vsock_cid) != 0) {
                fprintf(stderr, "rbt_wl_shim: invalid --vsock-cid\n");
                return 2;
            }
        } else if (strcmp(argv[i], "--vsock-port") == 0 && i + 1 < argc) {
            if (parse_u32(argv[++i], &vsock_port) != 0) {
                fprintf(stderr, "rbt_wl_shim: invalid --vsock-port\n");
                return 2;
            }
        } else if (strcmp(argv[i], "--ready-stdout") == 0) {
            notify = true;
        } else if (strcmp(argv[i], "--once") == 0) {
            once = true;
        } else {
            fprintf(stderr,
                    "usage: %s [--listen PATH] [--host-unix PATH | "
                    "--vsock-cid N --vsock-port N] [--once] [--ready-stdout]\n",
                    argv[0]);
            return 2;
        }
    }

    listen_fd = rbt_wl_listen_unix(listen_path, !notify);
    if (listen_fd < 0) {
        fprintf(stderr, "rbt_wl_shim: listen(%s) failed: %s\n",
                listen_path, strerror(errno));
        return 1;
    }

    /* A supervised launch must not race bind() or replace a live session. */
    if (notify && write(STDOUT_FILENO, "1", 1) != 1) {
        (void)unlink(listen_path);
        return 1;
    }
    if (!once) {
        struct sigaction sa;
        memset(&sa, 0, sizeof(sa));
        sa.sa_handler = SIG_IGN;
        sa.sa_flags = SA_NOCLDWAIT;
        (void)sigaction(SIGCHLD, &sa, NULL);
    }

    for (;;) {
        int client_fd = accept4(listen_fd, NULL, NULL, SOCK_CLOEXEC);
        int host_fd;
        rbt_wl_conn_t conn;
        int rc;

        if (client_fd < 0) {
            if (errno == EINTR) {
                continue;
            }
            fprintf(stderr, "rbt_wl_shim: accept failed: %s\n", strerror(errno));
            close(listen_fd);
            (void)unlink(listen_path);
            return 1;
        }

        if (!once) {
            pid_t pid = fork();
            if (pid < 0) {
                fprintf(stderr, "rbt_wl_shim: fork failed: %s\n", strerror(errno));
                close(client_fd);
                continue;
            }
            if (pid > 0) {
                close(client_fd);
                continue;
            }
            close(listen_fd);
        }

        host_fd = host_unix ? rbt_wl_connect_host_unix(host_unix)
                            : rbt_wl_connect_host_vsock(vsock_cid, vsock_port);
        if (host_fd < 0) {
            fprintf(stderr, "rbt_wl_shim: host connect failed: %s\n",
                    strerror(errno));
            close(client_fd);
            if (once) {
                close(listen_fd);
                (void)unlink(listen_path);
                return 1;
            }
            _exit(1);
        }

        if (rbt_wl_conn_init(&conn, client_fd, host_fd) != 0) {
            close(host_fd);
            close(client_fd);
            if (once) {
                close(listen_fd);
                (void)unlink(listen_path);
                return 1;
            }
            _exit(1);
        }

        rc = rbt_wl_conn_run(&conn);
        rbt_wl_conn_destroy(&conn);
        close(host_fd);
        close(client_fd);
        if (once) {
            close(listen_fd);
            (void)unlink(listen_path);
            return rc == 0 ? 0 : 1;
        }
        _exit(rc == 0 ? 0 : 1);
    }
}
#endif /* RBT_NO_MAIN */
