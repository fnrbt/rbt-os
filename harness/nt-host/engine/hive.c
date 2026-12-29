/* Registry checkpoints: files on the private CowFs hive volume.
 *
 * Each generation replaces the older of two bank files, so the newest committed
 * one is untouched until its successor is complete. A bank is committed by its
 * manifest, which is written last. A crash before that leaves a bank which is
 * recognizably uncommitted.
 *
 * The marker file is created after the first commit, and stays. With it, an
 * instance without a usable bank has lost its registry, and must not start with
 * a new one. Without it, nothing was ever committed here: start from the sector
 * banks of older versions if there are any, or else from nothing. The sector
 * banks are only ever read, and only until the first commit. */
#include <ntoskrnl.h>
#include "hive.h"
#include "documents.h"

#define RBT_HIVE_QUERY 0x37000000u
#define RBT_HIVE_READ  0x37100000u
#define RBT_HIVE_EXCHANGE ((PUCHAR)(ULONG_PTR)0x8000035000ULL)
#define RBT_HIVE_BANK_SECTORS 512u
#define RBT_HIVE_GRANT_SECTORS (2u * RBT_HIVE_BANK_SECTORS)
#define RBT_HIVE_SLOT_SECTORS 128u
#define RBT_HIVE_SLOT_BYTES (RBT_HIVE_SLOT_SECTORS * HSECTOR_SIZE)
/* All images of a bank file. Loading needs a flat copy of one image besides the
 * hives themselves, from a 4 MiB pool. Never save what could not be loaded. */
#define RBT_HIVE_SET_BYTES (1024u * 1024u)
#define RBT_HIVE_IMAGE_TAG 'ihbR'

extern LONG64 RbtCall(ULONG);

/* Little-endian AMD64 disk format. CRC32 covers the entire sector with
 * Checksum zero. The image checksums cover exactly Length bytes.
 *
 * In a bank file, the manifest is at offset 0 and the images follow each other
 * from HBLOCK_SIZE. In a sector bank, each image has a slot of a fixed size. */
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

typedef struct {
    UCHAR Magic[8];
    ULONG Identity;
    ULONG Checksum; /* CRC32 of the fields above. */
} RBT_HIVE_MARKER;

C_ASSERT(sizeof(RBT_HIVE_MANIFEST) == HSECTOR_SIZE);
C_ASSERT(FIELD_OFFSET(RBT_HIVE_MANIFEST, Checksum) == 40);
C_ASSERT(sizeof(RBT_HIVE_MARKER) == 16);
C_ASSERT(1 + RbtHiveCount * RBT_HIVE_SLOT_SECTORS <= RBT_HIVE_BANK_SECTORS);

typedef enum { HiveSectors, HiveFiles } HIVE_SOURCE;

typedef enum {
    BankUncommitted, /* Absent, or has no manifest yet. */
    BankCommitted,
    BankDamaged,
} BANK_STATE;

static const UCHAR manifest_magic[2][8] = {
    [HiveSectors] = { 'R', 'B', 'T', 'H', 'I', 'V', 'E', '1' },
    [HiveFiles] = { 'R', 'B', 'T', 'H', 'I', 'V', 'E', '2' },
};
static const UCHAR marker_magic[8] = { 'R', 'B', 'T', 'H', 'I', 'V', 'E', 'S' };
static const UCHAR blank_sector[HSECTOR_SIZE];

static UNICODE_STRING bank_paths[2] = {
    RTL_CONSTANT_STRING(L"\\hives.0"), RTL_CONSTANT_STRING(L"\\hives.1"),
};
static UNICODE_STRING marker_path = RTL_CONSTANT_STRING(L"\\hives.id");

/* Only used while the boot thread loads or saves, which is never concurrent. */
static RBT_HIVE_MANIFEST manifests[2];
static BOOLEAN marked; /* The marker file is complete. */

/* Only installed during the exclusive checkpoint. */
static struct {
    PHHIVE Hive;
    ULONG64 File;
    ULONG Base; /* The image's offset in the file. */
    ULONG Length;
} writer;

static ULONG bank_index(ULONG generation)
{
    return (generation - 1) & 1;
}

static BOOLEAN is_blank(const VOID *sector)
{
    return RtlCompareMemory(sector, blank_sector, HSECTOR_SIZE) == HSECTOR_SIZE;
}

static NTSTATUS read_sectors(ULONG lba, PUCHAR buffer, ULONG length)
{
    for (ULONG done = 0; done < length; done += HSECTOR_SIZE, ++lba) {
        if (RbtCall(RBT_HIVE_READ | lba)) return STATUS_REGISTRY_IO_FAILED;
        RtlCopyMemory(buffer + done, RBT_HIVE_EXCHANGE, HSECTOR_SIZE);
    }
    return STATUS_SUCCESS;
}

/* CowFs found damage under this file. Another bank can still be sound, unlike
 * after an I/O error, which might not last. */
static BOOLEAN is_damage(NTSTATUS status)
{
    return status == STATUS_FILE_CORRUPT_ERROR || status == STATUS_REGISTRY_CORRUPT;
}

static BOOLEAN valid_manifest(RBT_HIVE_MANIFEST *manifest, HIVE_SOURCE source, ULONG identity, ULONG index)
{
    const UCHAR *magic = manifest_magic[source];
    if (RtlCompareMemory(manifest->Magic, magic, sizeof(manifest->Magic)) != sizeof(manifest->Magic) ||
        !manifest->Generation || bank_index(manifest->Generation) != index ||
        manifest->Identity != identity ||
        RtlCompareMemory(manifest->Reserved, blank_sector, sizeof(manifest->Reserved)) != sizeof(manifest->Reserved))
        return FALSE;

    ULONG checksum = manifest->Checksum;
    manifest->Checksum = 0;
    ULONG computed = RtlComputeCrc32(0, (const UCHAR *)manifest, sizeof(*manifest));
    manifest->Checksum = checksum;
    if (computed != checksum) return FALSE;

    ULONG used = 0;
    for (ULONG i = 0; i < RbtHiveCount; ++i) {
        ULONG length = manifest->Images[i].Length;
        ULONG limit = source == HiveSectors ? RBT_HIVE_SLOT_BYTES : RBT_HIVE_SET_BYTES - used;
        if (length < 2 * HBLOCK_SIZE || length > limit || length % HBLOCK_SIZE)
            return FALSE;
        used += length;
    }
    return TRUE;
}

static BANK_STATE classify(RBT_HIVE_MANIFEST *manifest, HIVE_SOURCE source, ULONG identity, ULONG index)
{
    if (is_blank(manifest)) return BankUncommitted;
    return valid_manifest(manifest, source, identity, index) ? BankCommitted : BankDamaged;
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

static NTSTATUS load_bank(HIVE_SOURCE source, const RBT_HIVE_MANIFEST *manifest, PCMHIVE hives[RbtHiveCount])
{
    ULONG index = bank_index(manifest->Generation);
    ULONG capacity = 0;
    for (ULONG i = 0; i < RbtHiveCount; ++i)
        capacity = max(capacity, manifest->Images[i].Length);

    PUCHAR image = ExAllocatePoolWithTag(PagedPool, capacity, RBT_HIVE_IMAGE_TAG);
    if (!image) return STATUS_INSUFFICIENT_RESOURCES;

    ULONG64 file = 0;
    ULONG offset = HBLOCK_SIZE;
    ULONG i = 0;
    NTSTATUS status = STATUS_SUCCESS;
    if (source == HiveFiles) {
        status = RbtCowOpen(RbtCowHives, &bank_paths[index], FILE_OPEN, &file);
        if (!NT_SUCCESS(status)) goto done;
    }
    for (; i < RbtHiveCount; ++i) {
        ULONG length = manifest->Images[i].Length;
        if (source == HiveFiles)
            status = RbtCowTransfer(RbtCowHives, RbtCowOpRead, file, offset, image, length);
        else
            status = read_sectors(index * RBT_HIVE_BANK_SECTORS + 1 + i * RBT_HIVE_SLOT_SECTORS, image, length);
        if (!NT_SUCCESS(status)) break;
        offset += length;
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
    /* Everything read has been verified, so a failed close changes nothing. */
    if (source == HiveFiles) RbtCowClose(RbtCowHives, file, status);

done:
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

/* Load the newest committed generation, or the one before it if that is damaged. */
static NTSTATUS load_newest(HIVE_SOURCE source, const BANK_STATE states[2], ULONG identity,
                            PCMHIVE hives[RbtHiveCount], PULONG generation)
{
    ULONG newest = states[1] == BankCommitted &&
                   (states[0] != BankCommitted || manifests[1].Generation > manifests[0].Generation);
    for (ULONG n = 0; n < 2; ++n) {
        ULONG index = newest ^ n;
        const RBT_HIVE_MANIFEST *manifest = &manifests[index];
        if (states[index] != BankCommitted) continue;
        NTSTATUS status = load_bank(source, manifest, hives);
        if (NT_SUCCESS(status)) {
            *generation = manifest->Generation;
            return STATUS_SUCCESS;
        }
        if (!is_damage(status)) return status;
        DbgPrint("RBT hive rejected generation=%lu identity=%lu\n", manifest->Generation, identity);
    }
    return STATUS_REGISTRY_CORRUPT;
}

static NTSTATUS check_blank_grant(VOID)
{
    /* With no manifest, nonzero payload means the first checkpoint did
     * not commit. Do not mistake it for brand-new media. */
    for (ULONG lba = 1; lba < RBT_HIVE_GRANT_SECTORS; ++lba) {
        if (lba == RBT_HIVE_BANK_SECTORS) continue;
        if (RbtCall(RBT_HIVE_READ | lba)) return STATUS_REGISTRY_IO_FAILED;
        if (!is_blank(RBT_HIVE_EXCHANGE)) return STATUS_REGISTRY_CORRUPT;
    }
    return STATUS_SUCCESS;
}

/* The transport shares its exchange sector with disk.c, which starts later.
 * Success without a generation means that the grant is blank. */
static NTSTATUS load_legacy(ULONG identity, PCMHIVE hives[RbtHiveCount], PULONG generation)
{
    BANK_STATE states[2];
    for (ULONG i = 0; i < 2; ++i) {
        NTSTATUS status = read_sectors(i * RBT_HIVE_BANK_SECTORS, (PUCHAR)&manifests[i], sizeof(manifests[i]));
        if (!NT_SUCCESS(status)) return status;
        states[i] = classify(&manifests[i], HiveSectors, identity, i);
    }
    if (states[0] == BankUncommitted && states[1] == BankUncommitted) return check_blank_grant();
    NTSTATUS status = load_newest(HiveSectors, states, identity, hives, generation);
    if (NT_SUCCESS(status))
        DbgPrint("RBT hive migrating generation=%lu identity=%lu\n", *generation, identity);
    return status;
}

static NTSTATUS inspect_bank(ULONG index, ULONG identity, BANK_STATE *state)
{
    RBT_HIVE_MANIFEST *manifest = &manifests[index];
    ULONG64 file;
    ULONG size;
    *state = BankUncommitted;
    NTSTATUS status = RbtCowOpen(RbtCowHives, &bank_paths[index], FILE_OPEN, &file);
    if (status == STATUS_OBJECT_NAME_NOT_FOUND) return STATUS_SUCCESS;
    if (NT_SUCCESS(status)) {
        status = RbtCowSize(RbtCowHives, file, &size);
        if (NT_SUCCESS(status) && size) {
            /* The first request to a new file writes a whole blank manifest. */
            if (size < sizeof(*manifest)) status = STATUS_REGISTRY_CORRUPT;
            else status = RbtCowTransfer(RbtCowHives, RbtCowOpRead, file, 0, manifest, sizeof(*manifest));
            if (NT_SUCCESS(status)) *state = classify(manifest, HiveFiles, identity, index);
        }
        status = RbtCowClose(RbtCowHives, file, status);
    }
    if (*state == BankCommitted) {
        ULONG end = HBLOCK_SIZE;
        for (ULONG i = 0; i < RbtHiveCount; ++i) end += manifest->Images[i].Length;
        /* A bank file never shrinks: an earlier generation can have been larger. */
        if (size < end) *state = BankDamaged;
    }
    if (!is_damage(status)) return status;
    *state = BankDamaged;
    return STATUS_SUCCESS;
}

static VOID make_marker(RBT_HIVE_MARKER *marker, ULONG identity)
{
    RtlCopyMemory(marker->Magic, marker_magic, sizeof(marker->Magic));
    marker->Identity = identity;
    marker->Checksum = RtlComputeCrc32(0, (const UCHAR *)marker, FIELD_OFFSET(RBT_HIVE_MARKER, Checksum));
}

/* An empty marker comes from a crash just after its creation. It is not complete,
 * but its existence already proves that a bank was committed. */
static NTSTATUS read_marker(ULONG identity, PBOOLEAN exists)
{
    RBT_HIVE_MARKER marker, expected;
    ULONG64 file;
    ULONG size;
    *exists = marked = FALSE;
    NTSTATUS status = RbtCowOpen(RbtCowHives, &marker_path, FILE_OPEN, &file);
    if (status == STATUS_OBJECT_NAME_NOT_FOUND) return STATUS_SUCCESS;
    if (!NT_SUCCESS(status)) return status;
    *exists = TRUE;
    status = RbtCowSize(RbtCowHives, file, &size);
    if (NT_SUCCESS(status) && size) {
        make_marker(&expected, identity);
        if (size != sizeof(marker)) status = STATUS_REGISTRY_CORRUPT;
        else status = RbtCowTransfer(RbtCowHives, RbtCowOpRead, file, 0, &marker, sizeof(marker));
        if (NT_SUCCESS(status)) {
            marked = RtlCompareMemory(&marker, &expected, sizeof(marker)) == sizeof(marker);
            if (!marked) status = STATUS_REGISTRY_CORRUPT;
        }
    }
    return RbtCowClose(RbtCowHives, file, status);
}

/* Call only with a committed bank. */
static NTSTATUS write_marker(ULONG identity)
{
    RBT_HIVE_MARKER marker;
    ULONG64 file;
    if (marked) return STATUS_SUCCESS;
    make_marker(&marker, identity);
    NTSTATUS status = RbtCowOpen(RbtCowHives, &marker_path, FILE_OPEN_IF, &file);
    if (!NT_SUCCESS(status)) return status;
    status = RbtCowTransfer(RbtCowHives, RbtCowOpWrite, file, 0, &marker, sizeof(marker));
    if (NT_SUCCESS(status)) status = RbtCowTransfer(RbtCowHives, RbtCowOpFlush, file, 0, NULL, 0);
    status = RbtCowClose(RbtCowHives, file, status);
    if (NT_SUCCESS(status)) marked = TRUE;
    return status;
}

NTSTATUS RbtLoadHiveSet(ULONG identity, PCMHIVE hives[RbtHiveCount],
                        PBOOLEAN granted, PULONG generation)
{
    BANK_STATE states[2];
    BOOLEAN exists;
    *granted = FALSE;
    *generation = 0;
    LONG64 sectors = RbtCall(RBT_HIVE_QUERY);
    NTSTATUS status = read_marker(identity, &exists);
    if (status == STATUS_NO_SUCH_DEVICE) {
        if (!sectors) return STATUS_SUCCESS; /* Nothing persists in this instance. */
        /* A session on the old registry would lose every change it made. */
        DbgPrint("RBT hive: sector banks without a hive volume\n");
        return status;
    }
    if (!NT_SUCCESS(status)) return status;
    *granted = TRUE;

    for (ULONG i = 0; i < 2; ++i) {
        status = inspect_bank(i, identity, &states[i]);
        if (!NT_SUCCESS(status)) return status;
    }
    if (states[0] == BankCommitted || states[1] == BankCommitted) {
        status = load_newest(HiveFiles, states, identity, hives, generation);
        /* The crash may have come between the first commit and its marker. */
        return NT_SUCCESS(status) ? write_marker(identity) : status;
    }
    if (exists || states[0] == BankDamaged || states[1] == BankDamaged) return STATUS_REGISTRY_CORRUPT;
    if (!sectors) return STATUS_SUCCESS;
    if (sectors != RBT_HIVE_GRANT_SECTORS) return STATUS_REGISTRY_IO_FAILED;
    return load_legacy(identity, hives, generation);
}

static BOOLEAN CMAPI write_image(PHHIVE hive, ULONG type, PULONG offset, PVOID buffer, SIZE_T length)
{
    if (hive != writer.Hive || type != HFILE_TYPE_PRIMARY ||
        ((*offset | length) % HSECTOR_SIZE) || *offset > writer.Length || length > writer.Length - *offset)
        return FALSE;
    if (!NT_SUCCESS(RbtCowTransfer(RbtCowHives, RbtCowOpWrite, writer.File, writer.Base + *offset,
                                   buffer, (ULONG)length))) return FALSE;
    *offset += (ULONG)length;
    return TRUE;
}

/* The manifest commits the images, so the order of writes within one is not
 * important. RbtWriteHiveSet flushes them all together. */
static BOOLEAN CMAPI flush_image(PHHIVE hive, ULONG type, PLARGE_INTEGER offset, ULONG length)
{
    return hive == writer.Hive && type == HFILE_TYPE_PRIMARY && !offset && !length;
}

static BOOLEAN save_image(PCMHIVE cm, ULONG64 file, ULONG base, RBT_HIVE_IMAGE *image)
{
    PHHIVE hive = &cm->Hive;
    CmpLockHiveFlusherExclusive(cm);
    writer.Hive = hive;
    writer.File = file;
    writer.Base = base;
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
    static UCHAR blank[HSECTOR_SIZE]; /* Never written. RbtCowPrivate takes no const data. */
    ULONG index = bank_index(generation);
    RBT_HIVE_MANIFEST *manifest = &manifests[index];
    ULONG used = 0;
    ULONG64 file;
    NTSTATUS status = STATUS_SUCCESS;

    CmpLockRegistryExclusive();
    RtlZeroMemory(manifest, sizeof(*manifest));
    RtlCopyMemory(manifest->Magic, manifest_magic[HiveFiles], sizeof(manifest->Magic));
    manifest->Generation = generation;
    manifest->Identity = identity;
    for (ULONG i = 0; i < RbtHiveCount; ++i) {
        PHHIVE hive = &hives[i]->Hive;
        ULONG blocks = hive->Storage[Stable].Length;
        if (blocks >= (RBT_HIVE_SET_BYTES - used) / HBLOCK_SIZE) {
            status = STATUS_BUFFER_OVERFLOW;
            goto done;
        }
        if (!blocks || hive->BaseBlock->Length != blocks * HBLOCK_SIZE ||
            hive->BaseBlock->RootCell >= hive->BaseBlock->Length) {
            status = STATUS_REGISTRY_CORRUPT;
            goto done;
        }
        manifest->Images[i].Length = (blocks + 1) * HBLOCK_SIZE;
        used += manifest->Images[i].Length;
    }

    /* Withdraw the older bank's manifest before touching its images. The active
     * bank is untouched. */
    status = RbtCowOpen(RbtCowHives, &bank_paths[index], FILE_OPEN_IF, &file);
    if (!NT_SUCCESS(status)) goto done;
    status = RbtCowTransfer(RbtCowHives, RbtCowOpWrite, file, 0, blank, sizeof(blank));
    if (NT_SUCCESS(status)) status = RbtCowTransfer(RbtCowHives, RbtCowOpFlush, file, 0, NULL, 0);
    ULONG base = HBLOCK_SIZE;
    for (ULONG i = 0; NT_SUCCESS(status) && i < RbtHiveCount; ++i) {
        if (!save_image(hives[i], file, base, &manifest->Images[i])) status = STATUS_REGISTRY_IO_FAILED;
        base += manifest->Images[i].Length;
    }
    if (NT_SUCCESS(status)) status = RbtCowTransfer(RbtCowHives, RbtCowOpFlush, file, 0, NULL, 0);

    /* Publish only after all three complete images are durable. The manifest is
     * one atomic request. */
    if (NT_SUCCESS(status)) {
        manifest->Checksum = RtlComputeCrc32(0, (const UCHAR *)manifest, sizeof(*manifest));
        status = RbtCowTransfer(RbtCowHives, RbtCowOpWrite, file, 0, manifest, sizeof(*manifest));
    }
    if (NT_SUCCESS(status)) status = RbtCowTransfer(RbtCowHives, RbtCowOpFlush, file, 0, NULL, 0);
    status = RbtCowClose(RbtCowHives, file, status);
    if (NT_SUCCESS(status)) status = write_marker(identity);

done:
    CmpUnlockRegistry();
    return status;
}
