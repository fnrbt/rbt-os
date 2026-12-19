#include <ntoskrnl.h>
#include "hive.h"

#define RBT_HIVE_QUERY 0x37000000u
#define RBT_HIVE_READ  0x37100000u
#define RBT_HIVE_WRITE 0x37200000u
#define RBT_HIVE_FLUSH 0x37300000u
#define RBT_HIVE_EXCHANGE ((PUCHAR)(ULONG_PTR)0x8000035000ULL)
#define RBT_HIVE_BANK_SECTORS 512u
#define RBT_HIVE_GRANT_SECTORS (2u * RBT_HIVE_BANK_SECTORS)
#define RBT_HIVE_SLOT_SECTORS 128u
#define RBT_HIVE_SLOT_BYTES (RBT_HIVE_SLOT_SECTORS * HSECTOR_SIZE)
#define RBT_HIVE_IMAGE_TAG 'ihbR'

extern LONG64 RbtCall(ULONG);

/* Little-endian AMD64 disk format. CRC32 covers the entire sector with
 * Checksum zero. The image checksums cover exactly Length bytes. */
typedef struct {
    ULONG Length;
    ULONG Checksum;
} RBT_HIVE_IMAGE;

typedef struct {
    UCHAR Magic[8];
    ULONG Generation;
    ULONG Identity;
    RBT_HIVE_IMAGE Images[RbtHiveCount];
    ULONG Checksum;
    UCHAR Reserved[468];
} RBT_HIVE_MANIFEST;

C_ASSERT(sizeof(RBT_HIVE_MANIFEST) == HSECTOR_SIZE);
C_ASSERT(FIELD_OFFSET(RBT_HIVE_MANIFEST, Checksum) == 40);
C_ASSERT(1 + RbtHiveCount * RBT_HIVE_SLOT_SECTORS <= RBT_HIVE_BANK_SECTORS);

static const UCHAR manifest_magic[8] = { 'R', 'B', 'T', 'H', 'I', 'V', 'E', '1' };
static const UCHAR blank_sector[HSECTOR_SIZE];

/* Only installed during the exclusive checkpoint. The transport shares
 * its exchange sector with disk.c, and runs at boot or after disk I/O. */
static struct {
    PHHIVE Hive;
    ULONG Lba;
    ULONG Length;
} writer;

static ULONG bank_lba(ULONG generation)
{
    return ((generation - 1) & 1) * RBT_HIVE_BANK_SECTORS;
}

static ULONG image_lba(ULONG bank, ULONG slot)
{
    return bank + 1 + slot * RBT_HIVE_SLOT_SECTORS;
}

static BOOLEAN read_sectors(ULONG lba, PUCHAR buffer, ULONG count)
{
    for (ULONG i = 0; i < count; ++i) {
        if (RbtCall(RBT_HIVE_READ | (lba + i))) return FALSE;
        RtlCopyMemory(buffer + i * HSECTOR_SIZE, RBT_HIVE_EXCHANGE, HSECTOR_SIZE);
    }
    return TRUE;
}

static BOOLEAN valid_manifest(RBT_HIVE_MANIFEST *manifest, ULONG identity, ULONG bank)
{
    if (RtlCompareMemory(manifest->Magic, manifest_magic, sizeof(manifest_magic)) != sizeof(manifest_magic) ||
        !manifest->Generation || bank_lba(manifest->Generation) != bank ||
        manifest->Identity != identity ||
        RtlCompareMemory(manifest->Reserved, blank_sector, sizeof(manifest->Reserved)) != sizeof(manifest->Reserved))
        return FALSE;

    ULONG checksum = manifest->Checksum;
    manifest->Checksum = 0;
    ULONG computed = RtlComputeCrc32(0, (const UCHAR *)manifest, sizeof(*manifest));
    manifest->Checksum = checksum;
    if (computed != checksum) return FALSE;

    for (ULONG i = 0; i < RbtHiveCount; ++i) {
        ULONG length = manifest->Images[i].Length;
        if (length < 2 * HBLOCK_SIZE || length > RBT_HIVE_SLOT_BYTES || length % HBLOCK_SIZE)
            return FALSE;
    }
    return TRUE;
}

/* HINIT_MEMORY takes no buffer size and builds its bin map and free lists
 * before checking the registry tree. Bound those walks on the raw image
 * first. These images are private checkpoints, not an untrusted hive API. */
static BOOLEAN valid_image(PUCHAR image, ULONG length)
{
    PHBASE_BLOCK base = (PHBASE_BLOCK)image;
    if (base->Length != length - HBLOCK_SIZE || base->Minor > HSYS_MINOR_SUPPORTED ||
        base->RootCell >= base->Length || !HvpVerifyHiveHeader(base, HFILE_TYPE_PRIMARY))
        return FALSE;

    BOOLEAN found_root = FALSE;
    for (ULONG bin_offset = 0; bin_offset < base->Length;) {
        PHBIN bin = (PHBIN)(image + HBLOCK_SIZE + bin_offset);
        if (bin->Signature != HV_HBIN_SIGNATURE || bin->FileOffset != bin_offset ||
            !bin->Size || bin->Size % HBLOCK_SIZE || bin->Size > base->Length - bin_offset)
            return FALSE;

        for (ULONG cell_offset = sizeof(*bin); cell_offset < bin->Size;) {
            PHCELL cell = (PHCELL)((PUCHAR)bin + cell_offset);
            LONG size = cell->Size;
            ULONG extent = size < 0 ? 0u - (ULONG)size : (ULONG)size;
            if (!extent || (extent & 7) || extent > bin->Size - cell_offset)
                return FALSE;
            if (bin_offset + cell_offset == base->RootCell) {
                const ULONG header = sizeof(*cell) + FIELD_OFFSET(CM_KEY_NODE, Name);
                if (size >= 0 || extent < header) return FALSE;
                PCM_KEY_NODE root = (PCM_KEY_NODE)(cell + 1);
                if (root->Signature != CM_KEY_NODE_SIGNATURE || root->NameLength > extent - header)
                    return FALSE;
                found_root = TRUE;
            }
            cell_offset += extent;
        }
        bin_offset += bin->Size;
    }
    return found_root;
}

static NTSTATUS load_bank(const RBT_HIVE_MANIFEST *manifest, PCMHIVE hives[RbtHiveCount])
{
    ULONG bank = bank_lba(manifest->Generation);
    ULONG capacity = 0;
    for (ULONG i = 0; i < RbtHiveCount; ++i)
        capacity = max(capacity, manifest->Images[i].Length);

    PUCHAR image = ExAllocatePoolWithTag(PagedPool, capacity, RBT_HIVE_IMAGE_TAG);
    if (!image) return STATUS_INSUFFICIENT_RESOURCES;

    NTSTATUS status = STATUS_SUCCESS;
    ULONG i;
    for (i = 0; i < RbtHiveCount; ++i) {
        ULONG length = manifest->Images[i].Length;
        if (!read_sectors(image_lba(bank, i), image, length / HSECTOR_SIZE)) {
            status = STATUS_REGISTRY_IO_FAILED;
            break;
        }
        if (RtlComputeCrc32(0, image, length) != manifest->Images[i].Checksum ||
            !valid_image(image, length)) {
            status = STATUS_REGISTRY_CORRUPT;
            break;
        }
        status = CmpInitializeHive(&hives[i], HINIT_MEMORY, 0, HFILE_TYPE_PRIMARY,
                                   image, NULL, NULL, NULL, NULL, NULL,
                                   CM_CHECK_REGISTRY_PURGE_VOLATILES | CM_CHECK_REGISTRY_VALIDATE_HIVE);
        if (!NT_SUCCESS(status)) break;
    }
    ExFreePoolWithTag(image, RBT_HIVE_IMAGE_TAG);
    if (!NT_SUCCESS(status)) {
        while (i) {
            --i;
            CmpDestroyHive(hives[i]);
            hives[i] = NULL;
        }
    }
    return status;
}

static NTSTATUS check_blank_grant(VOID)
{
    /* With no manifest, nonzero payload means the first checkpoint did
     * not commit. Do not mistake it for brand-new media. */
    for (ULONG lba = 1; lba < RBT_HIVE_GRANT_SECTORS; ++lba) {
        if (lba == RBT_HIVE_BANK_SECTORS) continue;
        if (RbtCall(RBT_HIVE_READ | lba)) return STATUS_REGISTRY_IO_FAILED;
        if (RtlCompareMemory(RBT_HIVE_EXCHANGE, blank_sector, HSECTOR_SIZE) != HSECTOR_SIZE)
            return STATUS_REGISTRY_CORRUPT;
    }
    return STATUS_SUCCESS;
}

NTSTATUS RbtLoadHiveSet(ULONG identity, PCMHIVE hives[RbtHiveCount],
                        PBOOLEAN granted, PULONG generation)
{
    LONG64 sectors = RbtCall(RBT_HIVE_QUERY);
    *granted = sectors != 0;
    *generation = 0;
    if (!*granted) return STATUS_SUCCESS;
    if (sectors != RBT_HIVE_GRANT_SECTORS) return STATUS_REGISTRY_IO_FAILED;

    RBT_HIVE_MANIFEST manifests[2];
    ULONG ordered[2];
    ULONG count = 0;
    BOOLEAN blank = TRUE;
    for (ULONG i = 0; i < RTL_NUMBER_OF(manifests); ++i) {
        ULONG bank = i * RBT_HIVE_BANK_SECTORS;
        RBT_HIVE_MANIFEST *manifest = &manifests[i];
        if (!read_sectors(bank, (PUCHAR)manifest, 1)) return STATUS_REGISTRY_IO_FAILED;
        if (valid_manifest(manifest, identity, bank)) {
            if (count && manifest->Generation > manifests[ordered[0]].Generation) {
                ordered[1] = ordered[0];
                ordered[0] = i;
            } else {
                ordered[count] = i;
            }
            ++count;
        }
        blank = blank && RtlCompareMemory(manifest, blank_sector, sizeof(*manifest)) == sizeof(*manifest);
    }

    if (!count) return blank ? check_blank_grant() : STATUS_REGISTRY_CORRUPT;
    for (ULONG i = 0; i < count; ++i) {
        const RBT_HIVE_MANIFEST *manifest = &manifests[ordered[i]];
        NTSTATUS status = load_bank(manifest, hives);
        if (NT_SUCCESS(status)) {
            *generation = manifest->Generation;
            return STATUS_SUCCESS;
        }
        if (status != STATUS_REGISTRY_CORRUPT) return status;
        DbgPrint("RBT hive rejected generation=%lu identity=%lu\n", manifest->Generation, identity);
    }
    return STATUS_REGISTRY_CORRUPT;
}

static BOOLEAN CMAPI write_image(PHHIVE hive, ULONG type, PULONG offset, PVOID buffer, SIZE_T length)
{
    if (hive != writer.Hive || type != HFILE_TYPE_PRIMARY ||
        ((*offset | length) % HSECTOR_SIZE) || *offset > writer.Length || length > writer.Length - *offset)
        return FALSE;

    ULONG lba = writer.Lba + *offset / HSECTOR_SIZE;
    for (ULONG done = 0; done < length; done += HSECTOR_SIZE, ++lba) {
        RtlCopyMemory(RBT_HIVE_EXCHANGE, (PUCHAR)buffer + done, HSECTOR_SIZE);
        if (RbtCall(RBT_HIVE_WRITE | lba)) return FALSE;
    }
    *offset += (ULONG)length;
    return TRUE;
}

static BOOLEAN CMAPI flush_image(PHHIVE hive, ULONG type, PLARGE_INTEGER offset, ULONG length)
{
    return hive == writer.Hive && type == HFILE_TYPE_PRIMARY && !offset && !length &&
           !RbtCall(RBT_HIVE_FLUSH);
}

static BOOLEAN save_image(PCMHIVE cm, ULONG lba, RBT_HIVE_IMAGE *image)
{
    PHHIVE hive = &cm->Hive;
    CmpLockHiveFlusherExclusive(cm);
    writer.Hive = hive;
    writer.Lba = lba;
    writer.Length = image->Length;
    PFILE_WRITE_ROUTINE write = hive->FileWrite;
    PFILE_FLUSH_ROUTINE flush = hive->FileFlush;
    hive->FileWrite = write_image;
    hive->FileFlush = flush_image;
    BOOLEAN success = HvWriteHive(hive);
    hive->FileWrite = write;
    hive->FileFlush = flush;
    writer.Hive = NULL;
    if (success) {
        /* HvWriteHive just emitted these blocks and the final base block. */
        ULONG checksum = RtlComputeCrc32(0, (const UCHAR *)hive->BaseBlock, HBLOCK_SIZE);
        for (ULONG i = 0; i < hive->Storage[Stable].Length; ++i)
            checksum = RtlComputeCrc32(checksum,
                (const UCHAR *)hive->Storage[Stable].BlockList[i].BlockAddress, HBLOCK_SIZE);
        image->Checksum = checksum;
    }
    CmpUnlockHiveFlusher(cm);
    return success;
}

NTSTATUS RbtWriteHiveSet(ULONG identity, ULONG generation, PCMHIVE const hives[RbtHiveCount])
{
    RBT_HIVE_MANIFEST manifest = {0};
    RtlCopyMemory(manifest.Magic, manifest_magic, sizeof(manifest.Magic));
    manifest.Generation = generation;
    manifest.Identity = identity;
    ULONG bank = bank_lba(generation);

    NTSTATUS status = STATUS_SUCCESS;
    CmpLockRegistryExclusive();
    for (ULONG i = 0; i < RbtHiveCount; ++i) {
        PHHIVE hive = &hives[i]->Hive;
        ULONG blocks = hive->Storage[Stable].Length;
        if (blocks >= RBT_HIVE_SLOT_BYTES / HBLOCK_SIZE) {
            status = STATUS_BUFFER_OVERFLOW;
            goto done;
        }
        if (!blocks || hive->BaseBlock->Length != blocks * HBLOCK_SIZE ||
            hive->BaseBlock->RootCell >= hive->BaseBlock->Length) {
            status = STATUS_REGISTRY_CORRUPT;
            goto done;
        }
        manifest.Images[i].Length = (blocks + 1) * HBLOCK_SIZE;
    }
    for (ULONG i = 0; i < RbtHiveCount; ++i) {
        if (!save_image(hives[i], image_lba(bank, i), &manifest.Images[i])) {
            status = STATUS_REGISTRY_IO_FAILED;
            goto done;
        }
    }

    /* Publish only after all three complete images have reached the grant.
     * Until then, the active bank is untouched. */
    manifest.Checksum = RtlComputeCrc32(0, (const UCHAR *)&manifest, sizeof(manifest));
    RtlCopyMemory(RBT_HIVE_EXCHANGE, &manifest, HSECTOR_SIZE);
    if (RbtCall(RBT_HIVE_WRITE | bank) || RbtCall(RBT_HIVE_FLUSH)) status = STATUS_REGISTRY_IO_FAILED;

done:
    CmpUnlockRegistry();
    return status;
}
