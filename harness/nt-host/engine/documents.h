#pragma once

/* Mounts the CowFs drives, then G:. Before that, documents which older versions
 * kept in the DEFAULT hive are imported into D:. */
BOOLEAN NTAPI RbtStartDocuments(VOID);

/* Snapshot reads for G: and P: files below 4 GiB. A larger file has no document
 * size, so it is never silently truncated. CowFs files are not covered. */
BOOLEAN RbtDocumentSize(PFILE_OBJECT file, PULONG length);
NTSTATUS RbtReadDocument(PFILE_OBJECT file, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb);

/* Files on G: and P: opened with FILE_READ_DATA. Both work until the file
 * object is closed, not only while a handle is open. The buffer must be
 * kernel memory. Reads at or past the end return STATUS_END_OF_FILE. */
BOOLEAN RbtGameFileSize(PFILE_OBJECT file, PLARGE_INTEGER size);
NTSTATUS RbtReadGameFile(PFILE_OBJECT file, LONGLONG offset, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb);

/* The kernel's own files on the CowFs volumes. No drive letter leads to the
 * hive volume, so nothing on it can be named by an application. */
enum {
    RbtCowDocuments = 1, /* D: */
    RbtCowProfile = 2,   /* P: */
    RbtCowHives = 3,
};

enum {
    RbtCowOpOpen = 1,  /* data is an absolute UTF-16 path of length bytes, offset is the
                        * NT disposition (FILE_OPEN, FILE_CREATE or FILE_OPEN_IF),
                        * *transferred gets FILE_OPENED or FILE_CREATED */
    RbtCowOpClose = 2,
    RbtCowOpRead = 3,
    RbtCowOpWrite = 4,
    RbtCowOpFlush = 5,
    RbtCowOpMkdir = 6, /* As open, but for a directory. The handle must be closed. */
    RbtCowOpSize = 7,  /* *transferred gets the size */
};

/* In cow_volume.h. PASSIVE_LEVEL or APC_LEVEL, and usable before cow_start.
 *
 * - STATUS_NO_SUCH_DEVICE means that this instance was not granted the volume, and
 *   nothing else does. Any other failure to reach a volume has another status.
 * - Opens are for reading and writing, and never open a directory. The authority's
 *   status is returned unchanged, such as STATUS_OBJECT_NAME_NOT_FOUND.
 * - A read or write moves all of length, or fails. One of at most 3968 bytes is a
 *   single request to the authority, and so is atomic across a crash. The chunks
 *   of a longer write are sent in ascending order.
 * - Size returns STATUS_FILE_TOO_LARGE if it doesn't fit in 32 bits.
 * - handle and transferred are never NULL. data can be pageable, and is written
 *   only by a read. */
NTSTATUS RbtCowPrivate(ULONG volume, ULONG op, PULONG64 handle, ULONG64 offset,
                       PUCHAR data, ULONG length, PULONG transferred);

static inline NTSTATUS RbtCowOpen(ULONG volume, PUNICODE_STRING path, ULONG disposition, PULONG64 handle)
{
    ULONG information = 0;
    *handle = 0;
    return RbtCowPrivate(volume, RbtCowOpOpen, handle, disposition, (PUCHAR)path->Buffer, path->Length, &information);
}

/* Read, write or flush. */
static inline NTSTATUS RbtCowTransfer(ULONG volume, ULONG op, ULONG64 handle, ULONG64 offset,
                                      PVOID data, ULONG length)
{
    ULONG moved = 0;
    return RbtCowPrivate(volume, op, &handle, offset, data, length, &moved);
}

static inline NTSTATUS RbtCowSize(ULONG volume, ULONG64 handle, PULONG size)
{
    *size = 0;
    return RbtCowPrivate(volume, RbtCowOpSize, &handle, 0, NULL, 0, size);
}

/* Returns the first failure of status and the close itself. */
static inline NTSTATUS RbtCowClose(ULONG volume, ULONG64 handle, NTSTATUS status)
{
    NTSTATUS closed = RbtCowTransfer(volume, RbtCowOpClose, handle, 0, NULL, 0);
    return NT_SUCCESS(status) ? closed : status;
}
