#pragma once
/* RBTGAME1 volumes: a read-only installation and a small mutable profile.
 *
 * Portable, freestanding C over a sector callback; needs only memcpy, memset,
 * memcmp and strchr. The host allocates: rgm_probe reports the index size, rgm_mount
 * takes that memory. Nothing here allocates, recurses or puts a sector on the
 * stack. The caller serializes every call on one volume, because the volume
 * owns the scratch sectors.
 *
 * The format is little endian, like both targets. LBAs are volume relative.
 * Only a 16-byte record per slot stays in memory. Names stay on the media and
 * are read when a 32-bit hash of parent and name matches.
 *
 * Header word 6 is the launch policy. On an installation, 1 lets the path
 * rgm_log name the same path in the profile, as long as nothing is installed
 * there. Every other bit, and any policy on a profile, is invalid. */
#include <string.h>

typedef unsigned char rgm_u8;
typedef unsigned short rgm_u16;
typedef unsigned int rgm_u32;
typedef unsigned long long rgm_u64;

enum {
    RGM_SECTOR = 512,
    RGM_NAME = 240,
    RGM_BATCH = 8,
    RGM_INSTALL_SLOTS = 131072,
    RGM_PROFILE_SLOTS = 1024,
    RGM_PROFILE_SECTORS = 262144,
};

/* The only installation path that can name a profile file. */
static const rgm_u16 rgm_log[] = {
    'G', 'a', 'm', 'e', '\\', 'L', 'e', 'v', 'e', 'l', 's', '\\', 'i', 's', 'l', 'a', 'n', 'd', '\\',
    'b', 'e', 'n', 'c', 'h', 'm', 'a', 'r', 'k', '_', 'g', 'p', 'u', '.', 'l', 'o', 'g',
};
enum {
    RGM_LOG_LENGTH = sizeof(rgm_log) / sizeof(*rgm_log),
    RGM_LOG_LEAF = 17,                                   /* Length of the file name. */
    RGM_LOG_PARENT = RGM_LOG_LENGTH - RGM_LOG_LEAF - 1,  /* Length of the directory path. */
};
_Static_assert(RGM_LOG_PARENT == 18, "log path");

enum { RGM_FREE, RGM_FILE, RGM_DIRECTORY };

typedef enum {
    RGM_OK,
    RGM_IO,             /* The sector callback failed. */
    RGM_CORRUPT,        /* The media breaks the format contract. */
    RGM_INVALID,        /* Bad component: see rgm_name_valid. */
    RGM_NOT_FOUND,      /* The last component is missing. */
    RGM_PATH_NOT_FOUND, /* An earlier component is missing. */
    RGM_EXISTS,
    RGM_READ_ONLY,
    RGM_FULL,
    RGM_NOT_EMPTY,
    RGM_IS_DIRECTORY,
    RGM_NOT_DIRECTORY,
    RGM_EOF,
} rgm_status;

typedef struct {
    rgm_u32 parent, kind, start, sectors;
    rgm_u64 size;
    rgm_u32 length, reserved;
    rgm_u16 name[RGM_NAME];
} rgm_slot;
_Static_assert(sizeof(rgm_slot) == RGM_SECTOR, "slot layout");

typedef struct {
    rgm_u32 start, count;
} rgm_extent;

typedef struct {
    rgm_u32 parent : 30, kind : 2;
    rgm_u32 hash;
    union {
        rgm_extent extent; /* Sort scratch, only while mounting. */
        struct { rgm_u32 next, bucket; } link;
    } u;
} rgm_entry;

typedef rgm_status (*rgm_transfer)(void *context, int write, rgm_u32 lba, rgm_u32 count, void *bytes);
typedef rgm_status (*rgm_flush)(void *context);

typedef struct {
    void *context;
    rgm_transfer transfer;
    rgm_flush flush;
    rgm_u32 slots, total, data;
    int profile;
    int broken; /* A slot write failed, so its state on the media is unknown. */
    int private_log;     /* Installation only: the header enables rgm_log. */
    rgm_u32 log_parent;  /* Its directory slot once mounted, 0 if disabled. */
    rgm_entry *index;    /* Slot 0 is the root. */
    rgm_extent *extents; /* Profile only. */
    rgm_slot slot;       /* The last slot loaded, including its name. */
    union {
        rgm_u8 bytes[RGM_BATCH * RGM_SECTOR];
        rgm_u32 words[RGM_BATCH * RGM_SECTOR / 4];
        rgm_slot slots[RGM_BATCH];
    } scratch;
    rgm_u8 zero[RGM_BATCH * RGM_SECTOR];
} rgm_volume;

/* One per open slot. Mutations update the copy passed to them, so all opens
 * of a slot must share it. */
typedef struct {
    rgm_u32 slot, kind, start, sectors;
    rgm_u64 size;
} rgm_file;

typedef struct {
    rgm_u32 parent, length;
    const rgm_u16 *name;
    int trailing; /* A separator followed this component. */
} rgm_name;

static inline rgm_u16 rgm_fold(rgm_u16 c)
{
    return c >= 'a' && c <= 'z' ? (rgm_u16)(c - 32) : c;
}

static inline rgm_u32 rgm_hash(rgm_u32 parent, const rgm_u16 *name, rgm_u32 length)
{
    rgm_u32 hash = (2166136261u ^ parent) * 16777619u;
    while (length--) hash = (hash ^ rgm_fold(*name++)) * 16777619u;
    return hash ^ hash >> 15;
}

static inline int rgm_same(const rgm_u16 *a, rgm_u32 an, const rgm_u16 *b, rgm_u32 bn)
{
    if (an != bn) return 0;
    while (an--) if (rgm_fold(*a++) != rgm_fold(*b++)) return 0;
    return 1;
}

/* DOS device names, alone or before the first dot, ignoring spaces at the end
 * of that part. Matches RESERVED in scripts/nt_game_media.py. */
static inline int rgm_name_reserved(const rgm_u16 *name, rgm_u32 length)
{
    /* '#' stands for a digit from 1 to 9. */
    static const char devices[][8] = {
        "CON", "PRN", "AUX", "NUL", "COM#", "LPT#", "CONIN$", "CONOUT$", "CLOCK$",
    };
    rgm_u32 base = 0, device, at;
    while (base < length && name[base] != '.') ++base;
    while (base && name[base - 1] == ' ') --base;
    if (!base || base >= sizeof(*devices)) return 0;
    for (device = 0; device < sizeof(devices) / sizeof(*devices); ++device) {
        for (at = 0; at < base; ++at) {
            char c = devices[device][at];
            if (c == '#' ? name[at] < '1' || name[at] > '9' : rgm_fold(name[at]) != c) break;
        }
        if (at == base && !devices[device][base]) return 1;
    }
    return 0;
}

/* Must match unsafe_name in scripts/nt_game_media.py, which rejects a whole
 * profile over one bad name: printable ASCII only, without reserved names.
 * A final dot is invalid, which covers "." and "..". */
static inline int rgm_name_valid(const rgm_u16 *name, rgm_u32 length)
{
    rgm_u32 at;
    if (!length || length > RGM_NAME || name[length - 1] == '.' || name[length - 1] == ' ') return 0;
    for (at = 0; at < length; ++at)
        if (name[at] < ' ' || name[at] > '~' || strchr("\\/:*?\"<>|", name[at])) return 0;
    return !rgm_name_reserved(name, length);
}

static inline int rgm_slot_valid(const rgm_volume *v, const rgm_slot *s)
{
    if (s->reserved || s->length > RGM_NAME || !rgm_name_valid(s->name, s->length)) return 0;
    if (!s->sectors) return (s->kind == RGM_FILE || s->kind == RGM_DIRECTORY) && !s->start && !s->size;
    return s->kind == RGM_FILE && s->start >= v->data && s->start < v->total &&
           s->sectors <= v->total - s->start && s->size <= (rgm_u64)s->sectors * RGM_SECTOR;
}

/* Heap sort on extent.start, leaving the other index fields in place. */
static inline void rgm_sort(rgm_entry *e, rgm_u32 count)
{
    rgm_u32 begin = count / 2, end = count;
    while (end > 1) {
        rgm_extent item;
        rgm_u32 at, child;
        if (begin) {
            item = e[--begin].u.extent;
        } else {
            item = e[--end].u.extent;
            e[end].u.extent = e[0].u.extent;
        }
        for (at = begin; (child = 2 * at + 1) < end; at = child) {
            if (child + 1 < end && e[child + 1].u.extent.start > e[child].u.extent.start) ++child;
            if (e[child].u.extent.start <= item.start) break;
            e[at].u.extent = e[child].u.extent;
        }
        e[at].u.extent = item;
    }
}

/* Validate the header and report the index memory that rgm_mount needs. */
static inline rgm_status rgm_probe(rgm_volume *v, void *context, rgm_transfer transfer, rgm_flush flush,
                                   int profile, rgm_u32 capacity, rgm_u64 *memory)
{
    const rgm_u32 *word = v->scratch.words;
    rgm_status status;
    memset(v, 0, sizeof(*v));
    v->context = context;
    v->transfer = transfer;
    v->flush = flush;
    v->profile = !!profile;
    if (!capacity) return RGM_CORRUPT;
    status = transfer(context, 0, 0, 1, v->scratch.bytes);
    if (status) return status;
    if (memcmp(v->scratch.bytes, "RBTGAME1", 8) || word[2] != (rgm_u32)v->profile ||
        word[3] > RGM_INSTALL_SLOTS || word[5] != 1 + word[3] || word[4] < word[5] || word[4] > capacity ||
        word[6] > 1 || memcmp(v->scratch.bytes + 28, v->zero, RGM_SECTOR - 28)) return RGM_CORRUPT;
    if (profile && (word[3] != RGM_PROFILE_SLOTS || word[4] != RGM_PROFILE_SECTORS || word[6])) return RGM_CORRUPT;
    v->private_log = word[6] == 1;
    v->slots = word[3];
    v->total = word[4];
    v->data = word[5];
    *memory = (rgm_u64)(v->slots + 1) * (sizeof(rgm_entry) + (profile ? sizeof(rgm_extent) : 0));
    return RGM_OK;
}

static inline void rgm_fill(rgm_file *file, rgm_u32 slot, const rgm_slot *s)
{
    file->slot = slot;
    file->kind = s->kind;
    file->start = s->start;
    file->sectors = s->sectors;
    file->size = s->size;
}

/* Media is checked again here: bounds never rest on what mount once saw. */
static inline rgm_status rgm_load(rgm_volume *v, rgm_u32 slot, rgm_file *file)
{
    if (!slot) {
        memset(&v->slot, 0, sizeof(v->slot));
        v->slot.kind = RGM_DIRECTORY;
    } else {
        rgm_status status = v->transfer(v->context, 0, slot, 1, &v->slot);
        if (status) return status;
        if (!rgm_slot_valid(v, &v->slot) || v->slot.parent != v->index[slot].parent ||
            v->slot.kind != v->index[slot].kind) return RGM_CORRUPT;
    }
    if (file) rgm_fill(file, slot, &v->slot);
    return RGM_OK;
}

static inline void rgm_link(rgm_volume *v, rgm_u32 slot)
{
    rgm_u32 *bucket = &v->index[v->index[slot].hash % (v->slots + 1)].u.link.bucket;
    v->index[slot].u.link.next = *bucket;
    *bucket = slot;
}

static inline rgm_status rgm_walk(rgm_volume *v, rgm_u32 base, const rgm_u16 *path, rgm_u32 length,
                                  rgm_file *file, rgm_name *last);

static inline rgm_status rgm_mount(rgm_volume *v, void *memory)
{
    rgm_entry *index = memory;
    rgm_u32 slot, count = v->slots + 1, end = v->data;
    rgm_status status;
    v->index = index;
    memset(index, 0, count * sizeof(*index));
    index[0].kind = RGM_DIRECTORY;
    if (v->profile) {
        v->extents = (rgm_extent *)(index + count);
        memset(v->extents, 0, count * sizeof(*v->extents));
    }

    for (slot = 1; slot < count; ++slot) {
        const rgm_slot *s = &v->scratch.slots[(slot - 1) % RGM_BATCH];
        if (s == v->scratch.slots) {
            rgm_u32 batch = count - slot < RGM_BATCH ? count - slot : RGM_BATCH;
            status = v->transfer(v->context, 0, slot, batch, v->scratch.bytes);
            if (status) return status;
        }
        if (v->profile && s->kind == RGM_FREE) continue;
        /* Installations are preorder, which also rules out parent cycles. */
        if (!rgm_slot_valid(v, s) || s->parent >= (v->profile ? count : slot)) return RGM_CORRUPT;
        index[slot].parent = s->parent;
        index[slot].kind = s->kind;
        index[slot].hash = rgm_hash(s->parent, s->name, s->length);
        index[slot].u.extent.start = s->start;
        index[slot].u.extent.count = s->sectors;
        if (v->profile) v->extents[slot] = index[slot].u.extent;
    }

    rgm_sort(index, count);
    for (slot = 0; slot < count; ++slot) {
        rgm_extent extent = index[slot].u.extent;
        if (extent.count) {
            if (extent.start < end) return RGM_CORRUPT;
            end = extent.start + extent.count;
        }
        index[slot].u.link.next = index[slot].u.link.bucket = 0;
    }

    for (slot = 1; slot < count; ++slot) {
        rgm_u32 up = slot, steps = 0, other;
        if (!index[slot].kind) continue;
        if (index[index[slot].parent].kind != RGM_DIRECTORY) return RGM_CORRUPT;
        /* Any cycle contains a parent at or above its child. */
        if (index[slot].parent >= slot)
            while ((up = index[up].parent) != 0) if (++steps > v->slots) return RGM_CORRUPT;
        for (other = index[index[slot].hash % count].u.link.bucket; other; other = index[other].u.link.next) {
            if (index[other].hash != index[slot].hash || index[other].parent != index[slot].parent) continue;
            status = rgm_load(v, other, NULL);
            if (status) return status;
            v->scratch.slots[0] = v->slot;
            status = rgm_load(v, slot, NULL);
            if (status) return status;
            if (rgm_same(v->slot.name, v->slot.length, v->scratch.slots[0].name, v->scratch.slots[0].length))
                return RGM_CORRUPT;
        }
        rgm_link(v, slot);
    }

    if (v->private_log) {
        rgm_file parent;
        rgm_name last;
        status = rgm_walk(v, 0, rgm_log, RGM_LOG_PARENT, &parent, &last);
        if (status == RGM_IO) return status;
        if (status || parent.kind != RGM_DIRECTORY) return RGM_CORRUPT;
        v->log_parent = parent.slot;
    }
    return RGM_OK;
}

/* Look up one component. On success v->slot holds the entry's stored name. */
static inline rgm_status rgm_find(rgm_volume *v, rgm_u32 parent, const rgm_u16 *name, rgm_u32 length, rgm_file *file)
{
    rgm_u32 hash = rgm_hash(parent, name, length);
    rgm_u32 slot = v->index[hash % (v->slots + 1)].u.link.bucket;
    for (; slot; slot = v->index[slot].u.link.next) {
        rgm_status status;
        if (v->index[slot].hash != hash || v->index[slot].parent != parent) continue;
        status = rgm_load(v, slot, file);
        if (status || rgm_same(v->slot.name, v->slot.length, name, length)) return status;
    }
    return RGM_NOT_FOUND;
}

/* Resolve a backslash path below a directory slot; an empty path is that slot.
 * After RGM_NOT_FOUND, last names the entry that rgm_create could add. */
static inline rgm_status rgm_walk(rgm_volume *v, rgm_u32 base, const rgm_u16 *path, rgm_u32 length,
                                  rgm_file *file, rgm_name *last)
{
    rgm_status status = rgm_load(v, base, file);
    memset(last, 0, sizeof(*last));
    while (!status && length) {
        rgm_u32 used = 0;
        if (file->kind != RGM_DIRECTORY) return RGM_NOT_DIRECTORY;
        while (used < length && path[used] != '\\') ++used;
        if (!rgm_name_valid(path, used)) return RGM_INVALID;
        last->parent = file->slot;
        last->name = path;
        last->length = used;
        last->trailing = used < length;
        used += last->trailing;
        path += used;
        length -= used;
        status = rgm_find(v, last->parent, last->name, last->length, file);
        if (status == RGM_NOT_FOUND && length) return RGM_PATH_NOT_FOUND;
    }
    return !status && last->trailing && file->kind != RGM_DIRECTORY ? RGM_NOT_DIRECTORY : status;
}

/* Whether a path on the installation names the private log. The caller then
 * opens rgm_log from the root of the profile, never the path it was given.
 * An installed object of that name wins, and every lookup error means no. */
static inline int rgm_is_log(rgm_volume *v, rgm_u32 base, const rgm_u16 *path, rgm_u32 length)
{
    rgm_file file;
    rgm_name last;
    /* Compare the end first: almost no open gets past this to the media. */
    if (!v->log_parent || length < RGM_LOG_LEAF ||
        !rgm_same(path + length - RGM_LOG_LEAF, RGM_LOG_LEAF, rgm_log + RGM_LOG_PARENT + 1, RGM_LOG_LEAF)) return 0;
    return rgm_walk(v, base, path, length, &file, &last) == RGM_NOT_FOUND &&
           last.parent == v->log_parent && last.length == RGM_LOG_LEAF;
}

/* Find the first child at or after *slot, which must start at 1 or more.
 * Slots are stable, so deleting during enumeration skips nothing. */
static inline rgm_status rgm_next(rgm_volume *v, rgm_u32 directory, rgm_u32 *slot, rgm_file *file)
{
    for (; *slot <= v->slots; ++*slot)
        if (v->index[*slot].kind && v->index[*slot].parent == directory) return rgm_load(v, *slot, file);
    return RGM_NOT_FOUND;
}

static inline int rgm_empty(const rgm_volume *v, rgm_u32 directory)
{
    for (rgm_u32 slot = 1; slot <= v->slots; ++slot)
        if (v->index[slot].kind && v->index[slot].parent == directory) return 0;
    return 1;
}

static inline rgm_u32 rgm_available(const rgm_volume *v)
{
    rgm_u32 sectors = v->profile ? v->total - v->data : 0;
    for (rgm_u32 slot = 1; v->profile && slot <= v->slots; ++slot) sectors -= v->extents[slot].count;
    return sectors;
}

/* The range must lie inside the file's extent. */
static inline rgm_status rgm_bytes(rgm_volume *v, const rgm_file *file, int write, rgm_u64 offset,
                                   void *buffer, rgm_u32 length)
{
    rgm_u8 *bytes = buffer;
    while (length) {
        rgm_u32 lba = file->start + (rgm_u32)(offset / RGM_SECTOR);
        rgm_u32 skew = (rgm_u32)(offset % RGM_SECTOR), part = length - length % RGM_SECTOR;
        rgm_status status;
        if (skew || !part) {
            part = RGM_SECTOR - skew < length ? RGM_SECTOR - skew : length;
            status = v->transfer(v->context, 0, lba, 1, v->scratch.bytes);
            if (status) return status;
            if (write) {
                memcpy(v->scratch.bytes + skew, bytes, part);
                status = v->transfer(v->context, 1, lba, 1, v->scratch.bytes);
            } else {
                memcpy(bytes, v->scratch.bytes + skew, part);
            }
        } else {
            status = v->transfer(v->context, write, lba, part / RGM_SECTOR, bytes);
        }
        if (status) return status;
        bytes += part;
        offset += part;
        length -= part;
    }
    return RGM_OK;
}

static inline rgm_status rgm_read(rgm_volume *v, const rgm_file *file, rgm_u64 offset, void *buffer,
                                  rgm_u32 length, rgm_u32 *done)
{
    rgm_status status;
    *done = 0;
    if (file->kind != RGM_FILE) return RGM_IS_DIRECTORY;
    if (!length) return RGM_OK;
    if (offset >= file->size) return RGM_EOF;
    if (length > file->size - offset) length = (rgm_u32)(file->size - offset);
    status = rgm_bytes(v, file, 0, offset, buffer, length);
    if (!status) *done = length;
    return status;
}

/* Everything below changes the profile. Data reaches the media before the
 * slot that exposes it, and a slot is one sector. */
static inline rgm_status rgm_put(rgm_volume *v, rgm_u32 slot)
{
    rgm_status status = v->broken ? RGM_IO : v->transfer(v->context, 1, slot, 1, &v->slot);
    if (status) v->broken = 1;
    return status;
}

static inline rgm_status rgm_commit(rgm_volume *v, rgm_file *file, rgm_u32 start, rgm_u32 sectors, rgm_u64 size)
{
    rgm_status status = rgm_load(v, file->slot, NULL);
    if (status) return status;
    v->slot.start = start;
    v->slot.sectors = sectors;
    v->slot.size = size;
    status = rgm_put(v, file->slot);
    if (status) return status;
    v->extents[file->slot].start = start;
    v->extents[file->slot].count = sectors;
    rgm_fill(file, file->slot, &v->slot);
    return RGM_OK;
}

/* First fit at or after start, or exactly at start for growth in place.
 * Returns 0 if there is no room. Slot self does not count as occupied. */
static inline rgm_u32 rgm_place(const rgm_volume *v, rgm_u32 self, rgm_u32 start, rgm_u32 count, int exact)
{
    rgm_u32 slot = 1;
    while (count <= v->total - start) {
        const rgm_extent *e = v->extents;
        for (; slot <= v->slots; ++slot) {
            e = &v->extents[slot];
            if (slot != self && e->count && start < e->start + e->count && e->start < start + count) break;
        }
        if (slot > v->slots) return start;
        if (exact) return 0;
        start = e->start + e->count;
        slot = 1;
    }
    return 0;
}

static inline rgm_status rgm_reserve(rgm_volume *v, rgm_file *file, rgm_u64 size)
{
    rgm_u32 need, want, start, at, used;
    if (!v->profile) return RGM_READ_ONLY;
    if (file->kind != RGM_FILE) return RGM_IS_DIRECTORY;
    if (size > (rgm_u64)v->total * RGM_SECTOR) return RGM_FULL;
    need = (rgm_u32)((size + RGM_SECTOR - 1) / RGM_SECTOR);
    if (need <= file->sectors) return RGM_OK;

    /* Double the extent when that fits, otherwise take what is needed. */
    want = file->sectors * 2 > RGM_BATCH ? file->sectors * 2 : RGM_BATCH;
    if (want < need) want = need;
    for (;; want = need) {
        start = file->sectors ? rgm_place(v, file->slot, file->start, want, 1) : 0;
        if (!start) start = rgm_place(v, 0, v->data, want, 0);
        if (start) break;
        if (want == need) return RGM_FULL;
    }
    used = start == file->start ? 0 : (rgm_u32)((file->size + RGM_SECTOR - 1) / RGM_SECTOR);
    for (at = 0; at < used; at += RGM_BATCH) {
        rgm_u32 count = used - at < RGM_BATCH ? used - at : RGM_BATCH;
        rgm_status status = v->transfer(v->context, 0, file->start + at, count, v->scratch.bytes);
        if (!status) status = v->transfer(v->context, 1, start + at, count, v->scratch.bytes);
        if (status) return status;
    }
    return rgm_commit(v, file, start, want, file->size);
}

/* Reused extents hold old data, so every hole is written out as zeros. */
static inline rgm_status rgm_zero(rgm_volume *v, const rgm_file *file, rgm_u64 from, rgm_u64 to)
{
    while (from < to) {
        rgm_u32 part = (rgm_u32)(sizeof(v->zero) - from % RGM_SECTOR);
        rgm_status status;
        if (part > to - from) part = (rgm_u32)(to - from);
        status = rgm_bytes(v, file, 1, from, v->zero, part);
        if (status) return status;
        from += part;
    }
    return RGM_OK;
}

static inline rgm_status rgm_resize(rgm_volume *v, rgm_file *file, rgm_u64 size)
{
    rgm_status status = rgm_reserve(v, file, size);
    if (status || (size && size == file->size)) return status;
    if (!size) return file->sectors ? rgm_commit(v, file, 0, 0, 0) : RGM_OK;
    status = rgm_zero(v, file, file->size, size);
    return status ? status : rgm_commit(v, file, file->start, file->sectors, size);
}

static inline rgm_status rgm_write(rgm_volume *v, rgm_file *file, rgm_u64 offset, const void *buffer, rgm_u32 length)
{
    rgm_u64 end = offset + length;
    rgm_status status = end < offset ? RGM_FULL : rgm_reserve(v, file, length ? end : 0);
    if (status || !length) return status;
    status = rgm_zero(v, file, file->size, offset);
    if (!status) status = rgm_bytes(v, file, 1, offset, (void *)buffer, length);
    if (!status && end > file->size) status = rgm_commit(v, file, file->start, file->sectors, end);
    return status;
}

static inline rgm_status rgm_create(rgm_volume *v, rgm_u32 parent, const rgm_u16 *name, rgm_u32 length,
                                    rgm_u32 kind, rgm_file *file)
{
    rgm_u32 slot = 1;
    rgm_status status;
    if (!v->profile) return RGM_READ_ONLY;
    if (!rgm_name_valid(name, length)) return RGM_INVALID;
    if (v->index[parent].kind != RGM_DIRECTORY) return RGM_NOT_DIRECTORY;
    status = rgm_find(v, parent, name, length, file);
    if (status != RGM_NOT_FOUND) return status ? status : RGM_EXISTS;
    while (slot <= v->slots && v->index[slot].kind) ++slot;
    if (slot > v->slots) return RGM_FULL;
    memset(&v->slot, 0, sizeof(v->slot));
    v->slot.parent = parent;
    v->slot.kind = kind;
    v->slot.length = length;
    memcpy(v->slot.name, name, length * sizeof(*name));
    status = rgm_put(v, slot);
    if (status) return status;
    v->index[slot].parent = parent;
    v->index[slot].kind = kind;
    v->index[slot].hash = rgm_hash(parent, name, length);
    rgm_link(v, slot);
    rgm_fill(file, slot, &v->slot);
    return RGM_OK;
}

static inline rgm_status rgm_remove(rgm_volume *v, rgm_u32 slot)
{
    rgm_u32 *link;
    rgm_status status;
    if (!v->profile) return RGM_READ_ONLY;
    if (!slot) return RGM_INVALID;
    if (!rgm_empty(v, slot)) return RGM_NOT_EMPTY;
    memset(&v->slot, 0, sizeof(v->slot));
    status = rgm_put(v, slot);
    if (status) return status;
    link = &v->index[v->index[slot].hash % (v->slots + 1)].u.link.bucket;
    while (*link != slot) link = &v->index[*link].u.link.next;
    *link = v->index[slot].u.link.next;
    v->index[slot].kind = RGM_FREE;
    v->extents[slot].start = v->extents[slot].count = 0;
    return RGM_OK;
}

static inline rgm_status rgm_sync(rgm_volume *v)
{
    return v->profile ? v->flush(v->context) : RGM_OK;
}
