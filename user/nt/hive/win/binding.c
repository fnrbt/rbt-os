// Win64 bindings and native private-page proof for ReactOS CMLIB_HOST.
#include "../hive.h"
#include "cmlib.h"

__declspec(dllimport) NTSTATUS NtAllocateVirtualMemory(HANDLE, void **, ULONG_PTR, SIZE_T *, ULONG, ULONG);
__declspec(dllimport) NTSTATUS NtFreeVirtualMemory(HANDLE, void **, SIZE_T *, ULONG);
extern _Alignas(16) const UCHAR HiveImage[HIVE_IMAGE_BYTES];

PVOID NTAPI CmpAllocate(SIZE_T size, BOOLEAN paged, ULONG tag)
{
    (void)paged; (void)tag;
    void *base = NULL;
    if (!size) size = 1;
    return NtAllocateVirtualMemory((HANDLE)-1, &base, 0, &size, 0x3000, 4) == STATUS_SUCCESS ? base : NULL;
}

VOID NTAPI CmpFree(PVOID base, ULONG quota)
{
    (void)quota;
    SIZE_T size = 0;
    if (base && NtFreeVirtualMemory((HANDLE)-1, &base, &size, 0x8000) != STATUS_SUCCESS)
        __builtin_trap();
}

VOID NTAPI KeBugCheckEx(ULONG code, ULONG_PTR a, ULONG_PTR b, ULONG_PTR c, ULONG_PTR d)
{
    __builtin_trap();
}

void *memset(void *out, int value, size_t size)
{
    UCHAR *p = out;
    for (size_t i = 0; i < size; ++i) p[i] = (UCHAR)value;
    return out;
}

void *memcpy(void *out, const void *in, size_t size)
{
    UCHAR *p = out;
    const UCHAR *s = in;
    for (size_t i = 0; i < size; ++i) p[i] = s[i];
    return out;
}

void *memmove(void *out, const void *in, size_t size)
{
    if ((uintptr_t)out <= (uintptr_t)in) return memcpy(out, in, size);
    UCHAR *p = out;
    const UCHAR *s = in;
    while (size) { --size; p[size] = s[size]; }
    return out;
}

typedef struct {
    size_t bytes;
    uint8_t image[HIVE_IMAGE_BYTES];
} NativeStorage;

static int read_storage(uintptr_t descriptor, size_t offset, void *out, size_t bytes)
{
    const NativeStorage *storage = (const void *)descriptor;
    if (offset > storage->bytes || bytes > storage->bytes - offset) return 0;
    memcpy(out, storage->image + offset, bytes);
    return 1;
}

static int write_storage(uintptr_t descriptor, size_t offset, const void *data, size_t bytes)
{
    NativeStorage *storage = (void *)descriptor;
    if (offset > sizeof(storage->image) || bytes > sizeof(storage->image) - offset) return 0;
    memcpy(storage->image + offset, data, bytes);
    if (offset + bytes > storage->bytes) storage->bytes = offset + bytes;
    return 1;
}

static int flush_storage(uintptr_t descriptor)
{
    // This grant names private NT pages, not a file. Reopen is in-process.
    (void)descriptor;
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    return 1;
}

static uint32_t open_storage(NativeStorage *pages, int create, Hive **out)
{
    HiveStorage storage = { (uintptr_t)pages, pages->bytes, read_storage, write_storage, flush_storage };
    return HiveOpen(&storage, NULL, create, out);
}

static const uint16_t count_name[] = {'c', 'o', 'u', 'n', 't'};
enum { READ_WRITE = HIVE_QUERY_ACCESS | HIVE_SET_ACCESS, REG_DWORD = 4 };

static int query_count(Hive *hive, uint32_t expected)
{
    // Use one byte array in place, just as a transport can reuse a captured record.
    uint8_t record[HIVE_REQUEST_HEADER_BYTES + sizeof(count_name)];
    size_t size = HiveMakeRequest(record, sizeof(record), HIVE_QUERY_VALUE, count_name,
                                  sizeof(count_name) / sizeof(*count_name), 0, NULL, sizeof(expected));
    return size && HiveDispatch(hive, HIVE_QUERY_ACCESS, record, size, record, sizeof(record)) ==
               HIVE_REPLY_HEADER_BYTES + sizeof(expected) &&
           HiveReadU32(record) == HIVE_MESSAGE_VERSION && HiveReadU32(record + 4) == HIVE_SUCCESS &&
           HiveReadU32(record + 8) == REG_DWORD && HiveReadU32(record + 12) == sizeof(expected) &&
           HiveReadU32(record + HIVE_REPLY_HEADER_BYTES) == expected;
}

static int set_count(Hive *hive, unsigned rights, uint32_t count, uint32_t status, int truncate)
{
    uint8_t record[HIVE_REQUEST_HEADER_BYTES + sizeof(count_name) + sizeof(count)];
    uint8_t data[sizeof(count)];
    HiveWriteU32(data, count);
    size_t size = HiveMakeRequest(record, sizeof(record), HIVE_SET_VALUE, count_name,
                                  sizeof(count_name) / sizeof(*count_name), REG_DWORD, data, sizeof(data));
    return size && HiveDispatch(hive, rights, record, size - truncate, record, sizeof(record)) ==
               HIVE_REPLY_HEADER_BYTES &&
           HiveReadU32(record) == HIVE_MESSAGE_VERSION && HiveReadU32(record + 4) == status &&
           !HiveReadU32(record + 8) && !HiveReadU32(record + 12);
}

int HiveProbe(void)
{
    int result = 61;
    Hive *a = NULL, *b = NULL;
    NativeStorage *first = CmpAllocate(sizeof(*first), FALSE, 0);
    NativeStorage *second = CmpAllocate(sizeof(*second), FALSE, 0);
    if (!first || !second) goto done;
    first->bytes = sizeof(HiveImage);
    memcpy(first->image, HiveImage, sizeof(HiveImage));
    second->bytes = 0;

    result = 62;
    if (open_storage(first, 0, &a) != HIVE_SUCCESS || open_storage(second, 1, &b) != HIVE_SUCCESS)
        goto done;
    result = 63;
    if (!query_count(a, 0x1234abcd) ||
        !set_count(b, READ_WRITE, 0x87654321, HIVE_SUCCESS, 0) ||
        !set_count(a, READ_WRITE, 0x10203040, HIVE_SUCCESS, 0) ||
        !query_count(a, 0x10203040) || !query_count(b, 0x87654321))
        goto done;

    result = 64;
    if (!set_count(a, HIVE_QUERY_ACCESS, 0, HIVE_ACCESS_DENIED, 0) ||
        !set_count(a, READ_WRITE, 0, HIVE_INVALID_PARAMETER, 1) || !query_count(a, 0x10203040))
        goto done;

    result = 65;
    // Verify zero-copy Ring-3 RO view query in freestanding Win64 build too.
    void *ro_view = CmpAllocate(HIVE_RO_VIEW_BYTES, FALSE, 0);
    if (!ro_view) goto done;
    if (HiveAttachSharedView(a, ro_view, HIVE_RO_VIEW_BYTES) != HIVE_SUCCESS) {
        CmpFree(ro_view, 0);
        goto done;
    }
    HiveValueSlice slice;
    uint32_t gen0 = HiveSharedGeneration(a);
    if (HiveQueryValueZeroCopy(ro_view, HIVE_RO_VIEW_BYTES, count_name,
                               sizeof(count_name) / sizeof(*count_name), &slice) != HIVE_SUCCESS ||
        slice.type != REG_DWORD || slice.length != sizeof(uint32_t) ||
        slice.generation != gen0 ||
        (uintptr_t)slice.data < (uintptr_t)ro_view + 2 * HIVE_RO_PAGE_BYTES ||
        (uintptr_t)slice.data + slice.length > (uintptr_t)ro_view + HIVE_RO_VIEW_BYTES ||
        HiveReadU32((const uint8_t *)slice.data) != 0x10203040u) {
        HiveDetachSharedView(a);
        CmpFree(ro_view, 0);
        goto done;
    }
    if (!set_count(a, READ_WRITE, 0x20304050u, HIVE_SUCCESS, 0) ||
        HiveSharedGeneration(a) != gen0 + 2u ||
        HiveQueryValueZeroCopy(ro_view, HIVE_RO_VIEW_BYTES, count_name,
                               sizeof(count_name) / sizeof(*count_name), &slice) != HIVE_SUCCESS ||
        slice.generation != gen0 + 2u ||
        HiveReadU32((const uint8_t *)slice.data) != 0x20304050u) {
        HiveDetachSharedView(a);
        CmpFree(ro_view, 0);
        goto done;
    }
    HiveDetachSharedView(a);
    CmpFree(ro_view, 0);

    HiveClose(a);
    a = NULL;
    if (open_storage(first, 0, &a) != HIVE_SUCCESS || !query_count(a, 0x20304050u)) goto done;

    result = 66;
    HiveClose(b);
    b = NULL;
    second->image[FIELD_OFFSET(HBASE_BLOCK, CheckSum)] ^= 1;
    if (open_storage(second, 0, &b) == HIVE_REGISTRY_CORRUPT) result = 0;

done:
    if (a) HiveClose(a);
    if (b) HiveClose(b);
    CmpFree(first, 0);
    CmpFree(second, 0);
    return result;
}
