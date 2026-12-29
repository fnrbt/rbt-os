#pragma once
/* RbtCowPrivate, which documents.h describes. Included only by cow_volume.h,
 * after cow_buffer and cow_control.h.
 *
 * This needs no device, file object or IRP. The caller's data may be pageable:
 * it is staged in nonpaged memory, so none of it is touched during an exchange,
 * and no reply can reach it before being checked. */

#define COW_PRIVATE_CHUNK 65536u        /* The most data in one exchange. */
#define COW_PRIVATE_META ((ULONG)PAGE_SIZE) /* Holds any path. */

C_ASSERT(COW_PRIVATE_META >= COW_PAYLOAD);
C_ASSERT(FIELD_OFFSET(COW_REQUEST, Volume) == 100);

static VOID cow_private_begin(COW_HEAD *head, ULONG volume, ULONG op, ULONG64 handle)
{
    cow_begin(head, op, handle);
    head->Request.Volume = volume;
}

/* A request with no payload in either direction. It allocates nothing. */
static NTSTATUS cow_private_simple(ULONG volume, ULONG op, ULONG64 handle)
{
    COW_HEAD head;
    cow_private_begin(&head, volume, op, handle);
    return cow_control_exchange(&head, NULL, 0);
}

/* Closing also cleans up if that has not succeeded yet, so only its result
 * counts. If it fails, the authority keeps the handle, to be closed again. */
static NTSTATUS cow_private_close(ULONG volume, ULONG64 handle)
{
    cow_private_simple(volume, CowCleanup, handle);
    return cow_private_simple(volume, CowClose, handle);
}

static NTSTATUS cow_private_open(ULONG volume, BOOLEAN directory, ULONG disposition, const UCHAR *path,
                                 ULONG length, PUCHAR stage, ULONG capacity, PULONG64 handle, PULONG result)
{
    COW_HEAD head;
    cow_private_begin(&head, volume, CowOpen, 0);
    head.Request.Access = directory ? FILE_GENERIC_READ : FILE_GENERIC_READ | FILE_GENERIC_WRITE;
    head.Request.Share = directory ? FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE : FILE_SHARE_READ;
    head.Request.Disposition = disposition;
    head.Request.Options = FILE_SYNCHRONOUS_IO_NONALERT |
                           (directory ? FILE_DIRECTORY_FILE : FILE_NON_DIRECTORY_FILE);
    head.Request.Attributes = FILE_ATTRIBUTE_NORMAL;
    head.Request.NameBytes = length;
    RtlCopyMemory(stage, path, length);
    NTSTATUS status = cow_control_exchange(&head, stage, capacity);
    if (!NT_SUCCESS(status)) return status;

    const COW_REPLY *reply = &head.Reply;
    BOOLEAN opened = reply->Information == FILE_OPENED && disposition != FILE_CREATE;
    BOOLEAN created = reply->Information == FILE_CREATED && disposition != FILE_OPEN;
    BOOLEAN folder = (reply->Attributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
    if (!reply->Handle) return STATUS_DRIVER_INTERNAL_ERROR;
    if ((!opened && !created) || folder != directory) {
        cow_private_close(volume, reply->Handle);
        return STATUS_DRIVER_INTERNAL_ERROR;
    }
    *handle = reply->Handle;
    *result = reply->Information;
    return STATUS_SUCCESS;
}

/* Each exchange asks for as much as the stage holds. A read may come back in
 * smaller pieces, but must make progress. A write moves all of a chunk or fails. */
static NTSTATUS cow_private_transfer(ULONG volume, BOOLEAN write, ULONG64 handle, ULONG64 offset,
                                     PUCHAR data, ULONG length, PUCHAR stage, ULONG capacity)
{
    for (ULONG done = 0; done < length;) {
        ULONG part = min(length - done, capacity);
        COW_HEAD head;
        cow_private_begin(&head, volume, write ? CowWrite : CowRead, handle);
        head.Request.Offset = offset + done;
        if (write) {
            head.Request.DataBytes = part;
            RtlCopyMemory(stage, data + done, part);
        } else {
            head.Request.Length = part;
        }
        NTSTATUS status = cow_control_exchange(&head, stage, capacity);
        if (!NT_SUCCESS(status)) return status;

        const COW_REPLY *reply = &head.Reply;
        ULONG moved = reply->Information;
        if (reply->NameBytes || reply->DataBytes != (write ? 0 : moved) ||
            !moved || moved > part || (write && moved != part)) return STATUS_DRIVER_INTERNAL_ERROR;
        if (!write) RtlCopyMemory(data + done, stage, moved);
        done += moved;
    }
    return STATUS_SUCCESS;
}

/* The reply carries the file's path, which is not needed here. One too long to
 * send gives STATUS_BUFFER_OVERFLOW, with the size still valid. The reply's own
 * status tells that from an exchange which failed without a reply. */
static NTSTATUS cow_private_size(ULONG volume, ULONG64 handle, PUCHAR stage, ULONG capacity, PULONG size)
{
    COW_HEAD head;
    cow_private_begin(&head, volume, CowQuery, handle);
    NTSTATUS status = cow_control_exchange(&head, stage, capacity);
    if (status == STATUS_BUFFER_OVERFLOW && head.Reply.Magic == COW_MAGIC &&
        head.Reply.Status == (ULONG)STATUS_BUFFER_OVERFLOW) status = STATUS_SUCCESS;
    if (!NT_SUCCESS(status)) return status;
    if (head.Reply.Size > MAXULONG) return STATUS_FILE_TOO_LARGE;
    *size = (ULONG)head.Reply.Size;
    return STATUS_SUCCESS;
}

/* On failure transferred is zero, though some of the data may have moved. A
 * handle is zeroed by its close, unless that failed and must be repeated. */
NTSTATUS RbtCowPrivate(ULONG volume, ULONG op, PULONG64 handle, ULONG64 offset, PUCHAR data,
                       ULONG length, PULONG transferred)
{
    BOOLEAN opens = op == RbtCowOpOpen || op == RbtCowOpMkdir;
    BOOLEAN moves = op == RbtCowOpRead || op == RbtCowOpWrite;
    ULONG disposition = FILE_OPEN_IF, result = 0;
    NTSTATUS status;

    if (!handle || !transferred) return STATUS_INVALID_PARAMETER;
    *transferred = 0;
    if (volume < RbtCowDocuments || volume > RbtCowHives ||
        op < RbtCowOpOpen || op > RbtCowOpSize) return STATUS_INVALID_PARAMETER;
    if (opens) {
        *handle = 0;
        if (!data || !length || length % sizeof(WCHAR)) return STATUS_INVALID_PARAMETER;
        if (length > COW_PAYLOAD) return STATUS_NAME_TOO_LONG;
        if (op == RbtCowOpOpen) {
            if (offset != FILE_OPEN && offset != FILE_CREATE && offset != FILE_OPEN_IF)
                return STATUS_NOT_SUPPORTED;
            disposition = (ULONG)offset;
        }
    } else if (!*handle) {
        return STATUS_INVALID_HANDLE;
    }
    /* This also keeps a write clear of -1, which would append. */
    if (moves && ((length && !data) || offset > (ULONG64)MAXLONGLONG - length)) return STATUS_INVALID_PARAMETER;

    /* Without the grant, the shared page is not mapped. */
    if (RbtCall(COW_AVAILABLE)) return STATUS_NO_SUCH_DEVICE;

    if (op == RbtCowOpClose) {
        status = cow_private_close(volume, *handle);
        if (NT_SUCCESS(status)) *handle = 0;
        return status;
    }
    if (op == RbtCowOpFlush) return cow_private_simple(volume, CowFlush, *handle);
    if (moves && !length) return STATUS_SUCCESS;

    ULONG capacity = moves ? min(length, COW_PRIVATE_CHUNK) : COW_PRIVATE_META;
    PUCHAR stage = ExAllocatePoolWithTag(NonPagedPool, capacity, COW_TAG);
    if (!stage) return STATUS_INSUFFICIENT_RESOURCES;
    if (opens) {
        status = cow_private_open(volume, op == RbtCowOpMkdir, disposition, data, length,
                                  stage, capacity, handle, &result);
    } else if (moves) {
        status = cow_private_transfer(volume, op == RbtCowOpWrite, *handle, offset, data, length, stage, capacity);
        result = length;
    } else {
        status = cow_private_size(volume, *handle, stage, capacity, &result);
    }
    ExFreePoolWithTag(stage, COW_TAG);
    if (NT_SUCCESS(status)) *transferred = result;
    return status;
}
