/* Which file system controls, locks and notifications an isolated client may
 * send to a CowFs volume, and with what arguments. These functions look at numbers
 * and at private copies only, so capture_test.c runs them on the host too. */
#pragma once

#define FSCTL_PAYLOAD_LIMIT 65536u /* Each way, and for the changes in a directory. */
#define FSCTL_REPARSE_LIMIT 16384u
#define FSCTL_REPARSE_HEADER 8u
#define FSCTL_REPARSE_GUID_HEADER 24u /* For tags that are not Microsoft's. */
#define FSCTL_TAG_MOUNT_POINT 0xa0000003u
#define FSCTL_TAG_SYMLINK 0xa000000cu
#define FSCTL_SYMLINK_RELATIVE 1u

/* The start of a reparse buffer. The name fields are those of a mount point or a
 * symbolic link, which has Flags after them. Offsets count from the end of the
 * fields. */
typedef struct {
    ULONG Tag;
    USHORT Bytes, Reserved;
    USHORT SubstituteOffset, SubstituteBytes, PrintOffset, PrintBytes;
    ULONG Flags;
} FSCTL_REPARSE;

/* Is this one of the admitted codes, with lengths that it can have? *rights gets
 * the rights of which the handle needs any one, or zero if NT asks for none. No
 * code but the query of allocated ranges has both an input and an output. */
static NTSTATUS fsctl_judge(ULONG code, ULONG in, ULONG out, ULONG *rights)
{
    BOOLEAN sized;
    *rights = 0;
    switch (code) {
    case FSCTL_SET_SPARSE: /* One BOOLEAN. Without it, TRUE. */
        *rights = FILE_WRITE_DATA | FILE_WRITE_ATTRIBUTES;
        sized = in <= 1 && !out;
        break;
    case FSCTL_SET_ZERO_DATA:
        *rights = FILE_WRITE_DATA;
        sized = in == 2 * sizeof(LONGLONG) && !out;
        break;
    case FSCTL_QUERY_ALLOCATED_RANGES:
        *rights = FILE_READ_DATA;
        sized = in == 2 * sizeof(LONGLONG) && out <= FSCTL_PAYLOAD_LIMIT;
        break;
    case FSCTL_SET_REPARSE_POINT:
        *rights = FILE_WRITE_DATA | FILE_WRITE_ATTRIBUTES;
        sized = in >= FSCTL_REPARSE_HEADER && in <= FSCTL_REPARSE_LIMIT && !out;
        break;
    case FSCTL_DELETE_REPARSE_POINT:
        *rights = FILE_WRITE_DATA | FILE_WRITE_ATTRIBUTES;
        sized = (in == FSCTL_REPARSE_HEADER || in == FSCTL_REPARSE_GUID_HEADER) && !out;
        break;
    case FSCTL_GET_REPARSE_POINT:
        *rights = FILE_READ_ATTRIBUTES;
        sized = !in && out >= FSCTL_REPARSE_HEADER && out <= FSCTL_PAYLOAD_LIMIT;
        break;
    case FSCTL_REQUEST_OPLOCK_LEVEL_1:
    case FSCTL_REQUEST_OPLOCK_LEVEL_2:
    case FSCTL_REQUEST_BATCH_OPLOCK:
    case FSCTL_REQUEST_FILTER_OPLOCK:
    case FSCTL_OPLOCK_BREAK_ACKNOWLEDGE:
    case FSCTL_OPLOCK_BREAK_ACK_NO_2:
    case FSCTL_OPBATCH_ACK_CLOSE_PENDING:
        sized = !in && !out;
        break;
    default:
        return STATUS_INVALID_DEVICE_REQUEST;
    }
    return sized ? STATUS_SUCCESS : STATUS_INVALID_PARAMETER;
}

static BOOLEAN fsctl_name(ULONG offset, ULONG bytes, ULONG space)
{
    return !((offset | bytes) & (sizeof(WCHAR) - 1)) && offset <= space && bytes <= space - offset;
}

/* A reparse buffer of `length` bytes, at least FSCTL_REPARSE_HEADER. If it names a
 * place outside its own volume, *target is that name, else target->Length is zero.
 * The caller decides whether the client may go there. */
static NTSTATUS fsctl_reparse(const VOID *data, ULONG length, BOOLEAN deleting, UNICODE_STRING *target)
{
    const FSCTL_REPARSE *point = data;
    target->Length = target->MaximumLength = 0;
    target->Buffer = NULL;
    /* Tags 0 and 1 and these bits are reserved. */
    if (point->Tag <= 1 || (point->Tag & 0x0fff0000u)) return STATUS_IO_REPARSE_TAG_INVALID;
    ULONG header = point->Tag & 0x80000000u ? FSCTL_REPARSE_HEADER : FSCTL_REPARSE_GUID_HEADER;
    if (length < header || point->Bytes != length - header) return STATUS_IO_REPARSE_DATA_INVALID;
    if (deleting) return point->Bytes ? STATUS_IO_REPARSE_DATA_INVALID : STATUS_SUCCESS;
    if (point->Tag != FSCTL_TAG_MOUNT_POINT && point->Tag != FSCTL_TAG_SYMLINK) return STATUS_SUCCESS;

    const BOOLEAN link = point->Tag == FSCTL_TAG_SYMLINK;
    const ULONG fields = link ? 12 : 8;
    if (point->Bytes < fields || !point->SubstituteBytes ||
        !fsctl_name(point->SubstituteOffset, point->SubstituteBytes, point->Bytes - fields) ||
        !fsctl_name(point->PrintOffset, point->PrintBytes, point->Bytes - fields) ||
        (link && (point->Flags & ~FSCTL_SYMLINK_RELATIVE))) return STATUS_IO_REPARSE_DATA_INVALID;
    if (link && point->Flags) return STATUS_SUCCESS;
    target->Buffer = (WCHAR *)((const UCHAR *)data + FSCTL_REPARSE_HEADER + fields + point->SubstituteOffset);
    target->Length = target->MaximumLength = point->SubstituteBytes;
    return STATUS_SUCCESS;
}

/* The two offsets of FILE_ZERO_DATA_INFORMATION, or the offset and length of
 * FILE_ALLOCATED_RANGE_BUFFER. */
static NTSTATUS fsctl_range(ULONG code, const LONGLONG *range)
{
    if (range[0] < 0 || range[1] < 0) return STATUS_INVALID_PARAMETER;
    if (code == FSCTL_SET_ZERO_DATA) return range[1] >= range[0] ? STATUS_SUCCESS : STATUS_INVALID_PARAMETER;
    return range[0] <= MAXLONGLONG - range[1] ? STATUS_SUCCESS : STATUS_INVALID_PARAMETER;
}

/* Lock ranges are unsigned, and may end with the last byte there is. */
static NTSTATUS fsctl_lock(ULONG64 offset, ULONG64 length)
{
    return length && offset + (length - 1) < offset ? STATUS_INVALID_LOCK_RANGE : STATUS_SUCCESS;
}

static NTSTATUS fsctl_notify(ULONG64 buffer, ULONG size, ULONG filter)
{
    if (!filter || (filter & ~(ULONG)FILE_NOTIFY_VALID_MASK) || size > FSCTL_PAYLOAD_LIMIT)
        return STATUS_INVALID_PARAMETER;
    return size && (buffer & (sizeof(ULONG) - 1)) ? STATUS_DATATYPE_MISALIGNMENT : STATUS_SUCCESS;
}
