/* Starts the drives that hold applications' files, and once per instance moves
 * the documents of older versions to D:.
 *
 * D: used to be a small RAM volume, saved as values of the DEFAULT hive's
 * Documents key. It is now an ordinary CowFs volume. The import only reads those
 * values. It never changes a file that it did not create itself, and it never
 * runs again once its record on the hive volume says that it is complete: from
 * then on a file missing from D: is one that the user deleted. */
#include <ntoskrnl.h>
#include "documents.h"

/* FsRtlIsNameInExpression is an ntoskrnl export alias for this RTL function. */
extern BOOLEAN NTAPI RtlIsNameInExpression(PUNICODE_STRING, PUNICODE_STRING, BOOLEAN, PWCH);

/* G: and its profile, when this instance has game media. */
#include "game_volume.h"
/* W:, D: and P:, for each CowFs grant, and RbtCowPrivate. */
#include "cow_volume.h"

#define DOC_TAG 'coDR'
/* The limits of the old volume, which the saved values can't exceed. */
#define DOC_COUNT 4
#define DOC_NAME 64
#define DOC_BYTES (2 * PAGE_SIZE)

enum { ImportStarted = 1, ImportComplete = 2 };

/* The record. Always written whole by one atomic request. While the import runs,
 * it names the only file on D: that can be incomplete. */
typedef struct {
    UCHAR Magic[8];
    ULONG Phase;
    ULONG NameBytes;
    WCHAR Name[DOC_NAME];
    ULONG Checksum; /* CRC32 of the fields above. */
} IMPORT_RECORD;

C_ASSERT(sizeof(IMPORT_RECORD) == 148);
C_ASSERT(FIELD_OFFSET(IMPORT_RECORD, Checksum) == 144);

typedef struct {
    ULONG64 File; /* The open record. */
    IMPORT_RECORD Record;
    union {
        KEY_VALUE_FULL_INFORMATION Info;
        UCHAR Bytes[sizeof(KEY_VALUE_FULL_INFORMATION) + DOC_NAME * sizeof(WCHAR) + DOC_BYTES];
    } Value;
    UCHAR Existing[DOC_BYTES];
} IMPORT;

static const UCHAR import_magic[8] = {'R', 'B', 'T', 'D', 'O', 'C', 'S', '1'};
static UNICODE_STRING import_path = RTL_CONSTANT_STRING(L"\\documents.state");
static UNICODE_STRING import_key = RTL_CONSTANT_STRING(L"\\Registry\\User\\.Default\\Documents");

static BOOLEAN valid_name(PCUNICODE_STRING name)
{
    ULONG n = name->Length / sizeof(WCHAR);
    if (!n || n >= DOC_NAME || name->Length % sizeof(WCHAR) ||
        name->Buffer[n - 1] == L'.' || name->Buffer[n - 1] == L' ') return FALSE;
    for (ULONG i = 0; i < n; ++i)
        if (name->Buffer[i] < L' ' || wcschr(L"\\/:*?\"<>|", name->Buffer[i])) return FALSE;
    return TRUE;
}

static ULONG record_checksum(const IMPORT_RECORD *record)
{
    return RtlComputeCrc32(0, (const UCHAR *)record, FIELD_OFFSET(IMPORT_RECORD, Checksum));
}

/* Durable on return. Without a name, the import is complete. */
static NTSTATUS write_record(IMPORT *import, PCUNICODE_STRING name)
{
    IMPORT_RECORD *record = &import->Record;
    RtlZeroMemory(record, sizeof(*record));
    RtlCopyMemory(record->Magic, import_magic, sizeof(record->Magic));
    record->Phase = name ? ImportStarted : ImportComplete;
    if (name) {
        record->NameBytes = name->Length;
        RtlCopyMemory(record->Name, name->Buffer, name->Length);
    }
    record->Checksum = record_checksum(record);
    NTSTATUS status = RbtCowTransfer(RbtCowHives, RbtCowOpWrite, import->File, 0, record, sizeof(*record));
    if (!NT_SUCCESS(status)) return status;
    return RbtCowTransfer(RbtCowHives, RbtCowOpFlush, import->File, 0, NULL, 0);
}

/* An empty file was created just before a crash, and says nothing yet. Refuse
 * anything else that is not a whole record, instead of importing again. */
static NTSTATUS read_record(IMPORT *import)
{
    IMPORT_RECORD *record = &import->Record;
    ULONG size;
    NTSTATUS status = RbtCowSize(RbtCowHives, import->File, &size);
    if (!NT_SUCCESS(status) || !size) return status;
    if (size != sizeof(*record)) return STATUS_FILE_CORRUPT_ERROR;
    status = RbtCowTransfer(RbtCowHives, RbtCowOpRead, import->File, 0, record, sizeof(*record));
    if (!NT_SUCCESS(status)) return status;
    if (RtlCompareMemory(record->Magic, import_magic, sizeof(import_magic)) != sizeof(import_magic) ||
        record->Checksum != record_checksum(record)) return STATUS_FILE_CORRUPT_ERROR;
    if (record->Phase == ImportComplete) return STATUS_SUCCESS;
    return record->Phase == ImportStarted && record->NameBytes && record->NameBytes < sizeof(record->Name) &&
           !(record->NameBytes % sizeof(WCHAR)) ? STATUS_SUCCESS : STATUS_FILE_CORRUPT_ERROR;
}

/* Was this file being written when an earlier import stopped? */
static BOOLEAN interrupted(const IMPORT *import, PCUNICODE_STRING name)
{
    const IMPORT_RECORD *record = &import->Record;
    return record->Phase == ImportStarted && record->NameBytes == name->Length &&
           RtlCompareMemory(record->Name, name->Buffer, name->Length) == name->Length;
}

/* Compare an open file with the saved document. *kept is set if they differ and
 * the file must stay as it is. Otherwise *done bytes are already there. */
static NTSTATUS compare_document(IMPORT *import, ULONG64 file, PCUNICODE_STRING name,
                                 const UCHAR *bytes, ULONG length, PULONG done, PBOOLEAN kept)
{
    ULONG size;
    NTSTATUS status = RbtCowSize(RbtCowDocuments, file, &size);
    if (status == STATUS_FILE_TOO_LARGE || (NT_SUCCESS(status) && size > length)) {
        *kept = TRUE;
        return STATUS_SUCCESS;
    }
    if (NT_SUCCESS(status) && size)
        status = RbtCowTransfer(RbtCowDocuments, RbtCowOpRead, file, 0, import->Existing, size);
    if (!NT_SUCCESS(status)) return status;
    /* Writes are in order, so an interrupted file is a prefix. The record tells
     * it from someone's own file that happens to be one. */
    *kept = RtlCompareMemory(import->Existing, bytes, size) != size ||
            (size != length && !interrupted(import, name));
    *done = size;
    return STATUS_SUCCESS;
}

static NTSTATUS import_document(IMPORT *import, PCUNICODE_STRING name, PUCHAR bytes, ULONG length)
{
    WCHAR chars[1 + DOC_NAME];
    UNICODE_STRING path = {(USHORT)(sizeof(WCHAR) + name->Length), sizeof(chars), chars};
    ULONG64 file;
    ULONG done = 0;
    BOOLEAN kept = FALSE;
    chars[0] = L'\\';
    RtlCopyMemory(chars + 1, name->Buffer, name->Length);

    NTSTATUS status = RbtCowOpen(RbtCowDocuments, &path, FILE_OPEN, &file);
    if (status == STATUS_OBJECT_NAME_NOT_FOUND) {
        /* Claim the name first. The previous document is already durable. */
        if (!interrupted(import, name)) {
            status = write_record(import, name);
            if (!NT_SUCCESS(status)) return status;
        }
        status = RbtCowOpen(RbtCowDocuments, &path, FILE_CREATE, &file);
        if (!NT_SUCCESS(status)) return status;
    } else if (status == STATUS_FILE_IS_A_DIRECTORY || status == STATUS_ACCESS_DENIED) {
        /* A directory or a read-only file: not made here. */
        kept = TRUE;
        status = STATUS_SUCCESS;
        goto report;
    } else {
        if (!NT_SUCCESS(status)) return status;
        status = compare_document(import, file, name, bytes, length, &done, &kept);
    }

    if (NT_SUCCESS(status) && !kept) {
        if (done < length)
            status = RbtCowTransfer(RbtCowDocuments, RbtCowOpWrite, file, done, bytes + done, length - done);
        if (NT_SUCCESS(status)) status = RbtCowTransfer(RbtCowDocuments, RbtCowOpFlush, file, 0, NULL, 0);
    }
    status = RbtCowClose(RbtCowDocuments, file, status);

report:
    if (NT_SUCCESS(status) && kept)
        DbgPrint("RBT documents: kept the existing D:\\%wZ; the old version is still in the registry\n", name);
    return status;
}

static NTSTATUS import_values(IMPORT *import)
{
    OBJECT_ATTRIBUTES attrs;
    HANDLE key;
    InitializeObjectAttributes(&attrs, &import_key, OBJ_KERNEL_HANDLE | OBJ_CASE_INSENSITIVE, NULL, NULL);
    NTSTATUS status = ZwOpenKey(&key, KEY_QUERY_VALUE, &attrs);
    if (status == STATUS_OBJECT_NAME_NOT_FOUND) return STATUS_SUCCESS;
    if (!NT_SUCCESS(status)) return status;

    PKEY_VALUE_FULL_INFORMATION value = &import->Value.Info;
    for (ULONG count = 0; NT_SUCCESS(status); ++count) {
        ULONG used;
        status = ZwEnumerateValueKey(key, count, KeyValueFullInformation, value, sizeof(import->Value), &used);
        if (status == STATUS_NO_MORE_ENTRIES) {
            status = STATUS_SUCCESS;
            break;
        }
        if (!NT_SUCCESS(status)) break;
        if (count == DOC_COUNT || value->NameLength >= DOC_NAME * sizeof(WCHAR) || value->Type != REG_BINARY ||
            value->DataLength > DOC_BYTES || (value->DataLength &&
            (value->DataOffset > used || value->DataLength > used - value->DataOffset))) {
            status = STATUS_DATA_ERROR;
            break;
        }
        UNICODE_STRING name = {(USHORT)value->NameLength, (USHORT)value->NameLength, value->Name};
        status = valid_name(&name) ?
            import_document(import, &name, (PUCHAR)value + value->DataOffset, value->DataLength) : STATUS_DATA_ERROR;
    }
    ZwClose(key);
    return status;
}

/* Runs before any application, and before D: has a letter. */
static NTSTATUS import_documents(VOID)
{
    ULONG64 file;
    /* Without a hive volume the registry is new in every session. */
    NTSTATUS status = RbtCowOpen(RbtCowHives, &import_path, FILE_OPEN_IF, &file);
    if (status == STATUS_NO_SUCH_DEVICE) return STATUS_SUCCESS;
    if (!NT_SUCCESS(status)) return status;

    IMPORT *import = ExAllocatePoolZero(PagedPool, sizeof(*import), DOC_TAG);
    if (!import) return RbtCowClose(RbtCowHives, file, STATUS_INSUFFICIENT_RESOURCES);
    import->File = file;
    status = read_record(import);
    if (NT_SUCCESS(status) && import->Record.Phase != ImportComplete) {
        status = import_values(import);
        if (status == STATUS_NO_SUCH_DEVICE) {
            /* Leave the import for a session that does have D:. */
            DbgPrint("RBT documents: no D: volume; saved documents are still in the registry\n");
            status = STATUS_SUCCESS;
        } else if (NT_SUCCESS(status)) {
            status = write_record(import, NULL);
        }
    }
    ExFreePoolWithTag(import, DOC_TAG);
    return RbtCowClose(RbtCowHives, file, status);
}

BOOLEAN RbtDocumentSize(PFILE_OBJECT file, PULONG length)
{
    LARGE_INTEGER size;
    if (!RbtGameFileSize(file, &size) || size.HighPart) return FALSE;
    *length = size.LowPart;
    return TRUE;
}

/* PAGE_READONLY mappings are snapshots, like the NLS file sections. */
NTSTATUS RbtReadDocument(PFILE_OBJECT file, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb)
{
    return RbtReadGameFile(file, 0, buffer, length, iosb);
}

BOOLEAN NTAPI RbtStartDocuments(VOID)
{
    NTSTATUS status = import_documents();
    if (!NT_SUCCESS(status)) {
        DbgPrint("RBT documents: import failed: 0x%08lx\n", (ULONG)status);
        return FALSE;
    }
    return cow_start() && (!RbtGameCapacity(FALSE) || game_start());
}
