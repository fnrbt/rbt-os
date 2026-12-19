#include "app-hive.h"
#include "cmlib.h"

enum {
    ArenaBytes = AppHiveBytes - AppHivePageBytes - HIVE_IMAGE_BYTES,
    // CMLIB requires a sector-aligned base block for a cluster of one sector.
    AllocationUnit = HSECTOR_SIZE,
    ArenaUnits = ArenaBytes / AllocationUnit,
};

typedef struct {
    uint32_t rights, image_bytes;
    uint8_t reserved[AppHivePageBytes - 2 * sizeof(uint32_t)];
    uint8_t image[HIVE_IMAGE_BYTES];
    uint8_t arena[ArenaBytes];
} AppHiveGrant;

_Static_assert(sizeof(AppHiveGrant) == AppHiveBytes, "hive grant layout");
_Static_assert(ArenaBytes % AllocationUnit == 0 && ArenaUnits <= UINT8_MAX,
               "arena run encoding");

// The projection is single-threaded and has only one active grant. No hive
// has resources outside its pages, and every successful set already synced.
// Rebinding can discard the old arena without accessing pages the owner took back.
typedef struct {
    AppHiveGrant *pages;
    Hive *hive;
    int writable;
    uint8_t runs[ArenaUnits];
} AppHiveBinding;

static AppHiveBinding binding;

int AppHiveBind(void *base, unsigned bytes, int writable)
{
    binding = (AppHiveBinding){0};
    if (!base || bytes < AppHiveBytes || (uintptr_t)base % AppHivePageBytes) return 0;
    AppHiveGrant *pages = base;
    if (pages->image_bytes && pages->image_bytes != HIVE_IMAGE_BYTES) return 0;
    binding.pages = pages;
    binding.writable = writable;
    return 1;
}

PVOID NTAPI CmpAllocate(SIZE_T bytes, BOOLEAN paged, ULONG tag)
{
    (void)paged;
    (void)tag;
    if (bytes > ArenaBytes) return NULL;
    unsigned units = bytes ? (unsigned)(bytes + AllocationUnit - 1) / AllocationUnit : 1;
    // A run length appears only at the head of an allocation. Walk past live
    // runs and use the first sufficiently large range of unallocated sectors.
    for (unsigned i = 0; i < ArenaUnits;) {
        if (binding.runs[i]) {
            i += binding.runs[i];
        } else {
            unsigned start = i;
            while (i < ArenaUnits && !binding.runs[i]) {
                if (++i - start == units) {
                    binding.runs[start] = (uint8_t)units;
                    return binding.pages->arena + start * AllocationUnit;
                }
            }
        }
    }
    return NULL;
}

VOID NTAPI CmpFree(PVOID base, ULONG quota)
{
    (void)quota;
    if (base) binding.runs[((uint8_t *)base - binding.pages->arena) / AllocationUnit] = 0;
}

VOID NTAPI KeBugCheckEx(ULONG code, ULONG_PTR a, ULONG_PTR b, ULONG_PTR c, ULONG_PTR d)
{
    (void)code; (void)a; (void)b; (void)c; (void)d;
    __builtin_trap();
}

static int read_image(uintptr_t descriptor, size_t offset, void *data, size_t bytes)
{
    const AppHiveGrant *pages = (const void *)descriptor;
    if (offset > pages->image_bytes || bytes > pages->image_bytes - offset) return 0;
    memcpy(data, pages->image + offset, bytes);
    return 1;
}

static int write_image(uintptr_t descriptor, size_t offset, const void *data, size_t bytes)
{
    AppHiveGrant *pages = (void *)descriptor;
    if (offset > sizeof(pages->image) || bytes > sizeof(pages->image) - offset) return 0;
    memcpy(pages->image + offset, data, bytes);
    return 1;
}

static int flush_image(uintptr_t descriptor)
{
    // The backing is private RAM, not a projected file or ambient registry.
    (void)descriptor;
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    return 1;
}

uint32_t AppHiveOpen(const uint16_t *label, int create, int *created, Hive **out)
{
    AppHiveGrant *pages = binding.pages;
    *created = 0;
    if (!binding.hive) {
        int empty = pages->image_bytes == 0;
        if (empty && !create) return HIVE_OBJECT_NAME_NOT_FOUND;
        HiveStorage storage = { (uintptr_t)pages, pages->image_bytes, read_image,
                                binding.writable ? write_image : NULL,
                                binding.writable ? flush_image : NULL };
        uint32_t status = HiveOpen(&storage, label, empty, &binding.hive);
        if (status != HIVE_SUCCESS) return status;
        if (empty) {
            pages->image_bytes = HIVE_IMAGE_BYTES;
            *created = 1;
        }
    }
    *out = binding.hive;
    return HIVE_SUCCESS;
}
