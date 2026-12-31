#ifndef NT_PRIVATE_HIVE_H
#define NT_PRIVATE_HIVE_H

#include <stddef.h>
#include <stdint.h>

enum {
    HIVE_IMAGE_BYTES = 8192,
    HIVE_RO_PAGE_BYTES = 4096,
    HIVE_RO_VIEW_PAGES = 3,
    HIVE_RO_VIEW_BYTES = HIVE_RO_PAGE_BYTES + HIVE_IMAGE_BYTES,
    HIVE_RO_MAGIC = 0x4F525648u,
    HIVE_RO_VERSION = 1u,
    HIVE_MAX_VALUES = 16,
    HIVE_MAX_NAME_UNITS = 32,
    HIVE_MAX_DATA_BYTES = 256,
    HIVE_MESSAGE_VERSION = 1,
    HIVE_QUERY_VALUE = 1,
    HIVE_SET_VALUE = 2,
    HIVE_QUERY_ACCESS = 1,
    HIVE_SET_ACCESS = 2,
    HIVE_REQUEST_HEADER_BYTES = 20,
    HIVE_REPLY_HEADER_BYTES = 16,
    HIVE_MAX_REQUEST_BYTES = HIVE_REQUEST_HEADER_BYTES + 2 * HIVE_MAX_NAME_UNITS + HIVE_MAX_DATA_BYTES,
    HIVE_MAX_REPLY_BYTES = HIVE_REPLY_HEADER_BYTES + HIVE_MAX_DATA_BYTES
};

#define HIVE_SUCCESS                 UINT32_C(0)
#define HIVE_INVALID_PARAMETER       UINT32_C(0xc000000d)
#define HIVE_NO_MEMORY               UINT32_C(0xc0000017)
#define HIVE_ACCESS_DENIED           UINT32_C(0xc0000022)
#define HIVE_BUFFER_TOO_SMALL        UINT32_C(0xc0000023)
#define HIVE_OBJECT_NAME_NOT_FOUND   UINT32_C(0xc0000034)
#define HIVE_INSUFFICIENT_RESOURCES  UINT32_C(0xc000009a)
#define HIVE_REGISTRY_CORRUPT        UINT32_C(0xc000014c)
#define HIVE_REGISTRY_IO_FAILED      UINT32_C(0xc000014d)
#define HIVE_NOT_REGISTRY_FILE       UINT32_C(0xc000015c)
#define HIVE_RETRY                   UINT32_C(0xc000022d)

// Read-only shared memory hive view layout (3 x 4 KiB pages = HIVE_RO_VIEW_BYTES):
//   Page 0 [0..4095]:     HiveSharedHeader (seqlock generation + status)
//   Page 1 [4096..8191]:  HBASE_BLOCK (4096 B)
//   Page 2 [8192..12287]: HBIN (4096 B)
// Writers (hive service) own the RW mapping and bump `generation` atomically
// (odd during update, even when stable). NT clients map all 3 pages strictly RO
// and query hive cells in-place in Ring 3 with 0 copies and 0 syscalls.
typedef struct {
    uint32_t magic;
    uint32_t version;
    uint32_t generation;
    uint32_t image_bytes;
    uint32_t root_cell;
    uint32_t io_failed;
    uint32_t reserved[10];
} HiveSharedHeader;

typedef struct {
    const void *data;    // Direct in-place pointer inside ro_view (0 copies!)
    uint32_t type;
    size_t length;
    uint32_t generation; // Seqlock generation observed for this consistent snapshot
} HiveValueSlice;

typedef struct Hive Hive;

// The owner lends exclusive, stable storage until HiveClose. Only a write
// grant supplies write_at and flush. The latter commits writes to its medium.
typedef struct {
    uintptr_t descriptor;
    size_t size_bytes;
    int (*read_at)(uintptr_t, size_t offset_bytes, void *, size_t bytes);
    int (*write_at)(uintptr_t, size_t offset_bytes, const void *, size_t bytes);
    int (*flush)(uintptr_t);
} HiveStorage;

// Private, single-root hives only. The optional UTF-16 label checks identity;
// it conveys no access. Creation requires empty writable storage.
uint32_t HiveOpen(const HiveStorage *, const uint16_t *label, int create, Hive **out);
void HiveClose(Hive *);

// Direct calls for an in-process consumer. The caller enforces key-handle
// rights and serializes access. Names are counted, without a terminator.
// A NULL query destination returns metadata only. Otherwise *bytes is the
// destination capacity; success or BUFFER_TOO_SMALL returns its required size.
uint32_t HiveQueryValue(Hive *, const uint16_t *name, size_t units,
                        uint32_t *type, void *data, size_t *bytes);
uint32_t HiveSetValue(Hive *, const uint16_t *name, size_t units,
                      uint32_t type, const void *data, size_t bytes);

static inline uint32_t HiveReadU32(const uint8_t *p)
{
    return (uint32_t)p[0] | (uint32_t)p[1] << 8 | (uint32_t)p[2] << 16 | (uint32_t)p[3] << 24;
}

static inline void HiveWriteU32(uint8_t *p, uint32_t n)
{
    for (unsigned i = 0; i < 4; ++i) p[i] = (uint8_t)(n >> (i * 8));
}

// All integers and UTF-16 code units are little endian. Request: version,
// operation, name bytes, type, data bytes, counted name without terminator,
// and (set only) data. For query, type is zero and data bytes is output capacity.
// An empty name selects the default value. Type is an opaque registry tag.
// Reply: version, NTSTATUS, type, data bytes, then data on successful query.
// BUFFER_TOO_SMALL returns the type and required length but no data.
//
// Dispatch one captured record. The server supplies the hive and access rights
// from the receiving endpoint's grant, never from the record. Serialize calls
// per hive. Returns actual reply bytes; zero means no header fit (no operation).
// The buffers are local to the dispatching process and may overlap.
size_t HiveDispatch(Hive *, unsigned granted, const void *request, size_t request_bytes,
                    void *reply, size_t reply_bytes);

// Client helper: returns the encoded length, or zero if the request cannot
// be encoded. For queries, data is NULL and bytes is the desired capacity.
size_t HiveMakeRequest(void *, size_t capacity, unsigned operation,
                       const uint16_t *name, size_t name_units,
                       uint32_t type, const void *data, size_t bytes);

// Attach a page-aligned RW shared memory region (>= HIVE_RO_VIEW_BYTES) to the
// hive service so every committed HiveSetValue publishes an atomic seqlock
// snapshot into the shared pages. Clients map the same pages read-only.
uint32_t HiveAttachSharedView(Hive *, void *rw_view, size_t view_bytes);
void HiveDetachSharedView(Hive *);
uint32_t HiveSharedGeneration(const Hive *);

// Ring-3 zero-copy, zero-syscall query directly against a read-only mapped
// hive shared view. Returns HIVE_SUCCESS with `out->data` pointing directly
// into `ro_view` (0 copies, 0 syscalls, 0 allocations), HIVE_OBJECT_NAME_NOT_FOUND
// if absent, HIVE_REGISTRY_IO_FAILED if the hive encountered a sticky write error,
// or HIVE_INVALID_PARAMETER / HIVE_REGISTRY_CORRUPT / HIVE_RETRY on invalid/busy view.
uint32_t HiveQueryValueZeroCopy(const void *ro_view, size_t view_bytes,
                                const uint16_t *name, size_t units,
                                HiveValueSlice *out);

#endif
