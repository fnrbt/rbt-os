#pragma once
/* G:, the read-only installation on RBTGAME1 media. Included only by
 * documents.c, after documents.h.
 *
 * P: is an ordinary CowFs volume (cow_volume.h). Older instances kept it on
 * RBTGAME1 media too. That old profile is only ever read, to import it into P:
 * once, before any application starts.
 *
 * Two locks. Requests covers a whole IRP and the bounce buffer. Media covers
 * the portable core and its scratch sectors. User memory is only touched
 * without Media: a fault there may itself be a mapped view that reads this
 * volume through RbtReadGameFile, which takes Media alone.
 *
 * The device uses neither buffered nor direct I/O. The I/O manager would
 * otherwise need a pool block as large as each read, from a 4 MiB pool.
 *
 * If the installation enables it, one missing log path on G: is reparsed to the
 * same path on P:. The file object which that opens belongs to P: alone. */
#include "game_media.h"

/* disk.c. LBAs are relative to the selected media; disk.c does the locking. */
extern ULONG RbtGameCapacity(BOOLEAN profile);
extern NTSTATUS RbtGameTransfer(BOOLEAN profile, BOOLEAN write, ULONG lba, ULONG count, PVOID bytes);

/* Defined below for nls.c. */
extern BOOLEAN RbtInstallExtent(PFILE_OBJECT file, PLARGE_INTEGER size, PULONG lba);

#define GAME_TAG 'maGR'
#define GAME_CHUNK 0x8000

typedef struct {
    FSRTL_COMMON_FCB_HEADER Header;
    SECTION_OBJECT_POINTERS Sections;
    SHARE_ACCESS Shares;
    LIST_ENTRY Link;
    rgm_file File;
    ULONG References; /* File objects not yet closed. */
} GAME_FILE;

typedef struct {
    ACCESS_MASK Access;
    ULONG Next; /* 0 is ".", 1 is "..", then slot + 1. */
    BOOLEAN Captured, Exact, Returned;
    UNICODE_STRING Pattern;
    WCHAR Chars[RGM_NAME];
} GAME_OPEN;

typedef struct {
    ERESOURCE Requests, Media;
    PDEVICE_OBJECT Device;
    LIST_ENTRY Files;
    PVOID Index;
    PUCHAR Bounce;
    rgm_volume Core;
} GAME_VOLUME;

static GAME_VOLUME *game_volume; /* G: */

static NTSTATUS game_status(rgm_status status)
{
    static const NTSTATUS map[] = {
        [RGM_OK] = STATUS_SUCCESS,
        [RGM_IO] = STATUS_IO_DEVICE_ERROR,
        [RGM_CORRUPT] = STATUS_FILE_CORRUPT_ERROR,
        [RGM_INVALID] = STATUS_OBJECT_NAME_INVALID,
        [RGM_NOT_FOUND] = STATUS_OBJECT_NAME_NOT_FOUND,
        [RGM_PATH_NOT_FOUND] = STATUS_OBJECT_PATH_NOT_FOUND,
        [RGM_EXISTS] = STATUS_OBJECT_NAME_COLLISION,
        [RGM_READ_ONLY] = STATUS_MEDIA_WRITE_PROTECTED,
        [RGM_FULL] = STATUS_DISK_FULL,
        [RGM_NOT_EMPTY] = STATUS_DIRECTORY_NOT_EMPTY,
        [RGM_IS_DIRECTORY] = STATUS_FILE_IS_A_DIRECTORY,
        [RGM_NOT_DIRECTORY] = STATUS_NOT_A_DIRECTORY,
        [RGM_EOF] = STATUS_END_OF_FILE,
    };
    return map[status];
}

/* The context is NULL for the installation, and anything else for the old
 * profile. disk.c refuses to write either of them. */
static rgm_status game_sectors(void *context, int write, rgm_u32 lba, rgm_u32 count, void *bytes)
{
    return NT_SUCCESS(RbtGameTransfer(context != NULL, write != 0, lba, count, bytes)) ? RGM_OK : RGM_IO;
}

static rgm_status game_flush(void *context)
{
    UNREFERENCED_PARAMETER(context);
    return RGM_READ_ONLY;
}

static VOID game_lock(PERESOURCE resource)
{
    FsRtlEnterFileSystem();
    ExAcquireResourceExclusiveLite(resource, TRUE);
}

static VOID game_unlock(PERESOURCE resource)
{
    ExReleaseResourceLite(resource);
    FsRtlExitFileSystem();
}

/* ---- The old profile ---- */

#define PROFILE_PATH 1984 /* The characters that fit in one CowFs request. */

enum { ProfileImporting = 1, ProfileComplete = 2 };

/* The state of the import, on the hive volume. Always written whole by one
 * atomic request.
 *
 * A file's slot is recorded before the file is created on P:, and only if P: has
 * nothing of that name. After an interruption the recorded slot is therefore the
 * one file that may be incomplete, and it is ours to finish. Any other file
 * found on P: is either complete or not ours, and is left alone. */
typedef struct {
    UCHAR Magic[8];
    ULONG State, Slot;
    ULONG64 Source; /* Identifies the old profile's slot table, 0 if there was none. */
} PROFILE_RECORD;
C_ASSERT(sizeof(PROFILE_RECORD) == 24);

/* Nonpaged, because disk.c copies sectors into Core. */
typedef struct {
    rgm_volume Core;
    PROFILE_RECORD Record;
    ULONG64 State; /* The open state file. */
    PVOID Index;
    PUCHAR Bounce; /* GAME_CHUNK bytes, borrowed from G:. */
    ULONG Kept;    /* Files that P: already had. */
    WCHAR Path[PROFILE_PATH];
} PROFILE_IMPORT;

static const UCHAR profile_magic[8] = {'R', 'B', 'T', 'G', 'P', 'I', 'M', '1'};
static UNICODE_STRING profile_state = RTL_CONSTANT_STRING(L"\\game-profile.state");

/* Make every directory of an absolute path on P:, keeping those that exist. */
static NTSTATUS profile_directories(const WCHAR *path, ULONG count)
{
    NTSTATUS status = STATUS_SUCCESS;
    for (ULONG end = 1; NT_SUCCESS(status) && end <= count; ++end) {
        ULONG64 handle = 0;
        ULONG information = 0;
        if (end < count && path[end] != L'\\') continue;
        status = RbtCowPrivate(RbtCowProfile, RbtCowOpMkdir, &handle, FILE_OPEN_IF, (PUCHAR)path,
                               end * sizeof(WCHAR), &information);
        if (NT_SUCCESS(status)) status = RbtCowClose(RbtCowProfile, handle, status);
    }
    return status;
}

/* Durable on return. */
static NTSTATUS profile_record(PROFILE_IMPORT *import, ULONG state, ULONG slot)
{
    PROFILE_RECORD *record = &import->Record;
    RtlCopyMemory(record->Magic, profile_magic, sizeof(profile_magic));
    record->State = state;
    record->Slot = slot;
    NTSTATUS status = RbtCowTransfer(RbtCowHives, RbtCowOpWrite, import->State, 0, record, sizeof(*record));
    if (!NT_SUCCESS(status)) return status;
    return RbtCowTransfer(RbtCowHives, RbtCowOpFlush, import->State, 0, NULL, 0);
}

/* An empty state file means that nothing has been changed yet. Refuse anything
 * else that is not a whole record, instead of importing again. */
static NTSTATUS profile_restore(PROFILE_IMPORT *import)
{
    PROFILE_RECORD *record = &import->Record;
    ULONG size;
    NTSTATUS status = RbtCowSize(RbtCowHives, import->State, &size);
    if (!NT_SUCCESS(status) || !size) return status;
    if (size != sizeof(*record)) return STATUS_FILE_CORRUPT_ERROR;
    status = RbtCowTransfer(RbtCowHives, RbtCowOpRead, import->State, 0, record, sizeof(*record));
    if (!NT_SUCCESS(status)) return status;
    return !memcmp(record->Magic, profile_magic, sizeof(profile_magic)) &&
           (record->State == ProfileImporting || record->State == ProfileComplete) &&
           record->Slot <= RGM_PROFILE_SLOTS ? STATUS_SUCCESS : STATUS_FILE_CORRUPT_ERROR;
}

/* Hash the header and the slot table. The result is 0 if there is no old profile
 * or both are blank. Anything else must then mount as a profile. */
static NTSTATUS profile_scan(PROFILE_IMPORT *import, PULONG64 source)
{
    const rgm_u32 *words = import->Core.scratch.words;
    ULONG capacity = RbtGameCapacity(TRUE), sectors = min(capacity, 1 + RGM_PROFILE_SLOTS), used = 0;
    ULONG64 hash = 14695981039346656037ULL;
    *source = 0;
    for (ULONG lba = 0; lba < sectors; lba += RGM_BATCH) {
        ULONG batch = min(sectors - lba, RGM_BATCH);
        NTSTATUS status = RbtGameTransfer(TRUE, FALSE, lba, batch, import->Core.scratch.bytes);
        if (!NT_SUCCESS(status)) return status;
        for (ULONG i = 0; i < batch * RGM_SECTOR / sizeof(ULONG); ++i) {
            used |= words[i];
            hash = (hash ^ words[i]) * 1099511628211ULL;
        }
    }
    if (used) *source = hash ? hash : 1;
    return STATUS_SUCCESS;
}

/* This validates the whole slot table. */
static NTSTATUS profile_mount(PROFILE_IMPORT *import)
{
    rgm_u64 memory;
    NTSTATUS status = game_status(rgm_probe(&import->Core, import, game_sectors, game_flush, TRUE,
                                            RbtGameCapacity(TRUE), &memory));
    if (!NT_SUCCESS(status)) return status;
    import->Index = ExAllocatePoolWithTag(PagedPool, (SIZE_T)memory, GAME_TAG);
    if (!import->Index) return STATUS_INSUFFICIENT_RESOURCES;
    return game_status(rgm_mount(&import->Core, import->Index));
}

/* Describe a slot, and build its absolute path at the end of import->Path. The
 * mount has ruled out parent cycles. */
static NTSTATUS profile_path(PROFILE_IMPORT *import, ULONG slot, rgm_file *file, PUNICODE_STRING path)
{
    const rgm_slot *loaded = &import->Core.slot;
    ULONG at = PROFILE_PATH;
    for (ULONG up = slot; up; up = import->Core.index[up].parent) {
        rgm_status status = rgm_load(&import->Core, up, up == slot ? file : NULL);
        if (status) return game_status(status);
        if (at < loaded->length + 1) return STATUS_NAME_TOO_LONG;
        at -= loaded->length;
        RtlCopyMemory(&import->Path[at], loaded->name, loaded->length * sizeof(WCHAR));
        import->Path[--at] = L'\\';
    }
    path->Buffer = &import->Path[at];
    path->Length = path->MaximumLength = (USHORT)((PROFILE_PATH - at) * sizeof(WCHAR));
    return STATUS_SUCCESS;
}

/* Fill a file that is new, or that an interrupted import left as a prefix. */
static NTSTATUS profile_copy(PROFILE_IMPORT *import, ULONG64 handle, const rgm_file *file)
{
    ULONG size;
    rgm_u32 moved = 0;
    NTSTATUS status = RbtCowSize(RbtCowProfile, handle, &size);
    /* Whatever the record says, a longer file is not a prefix of this one. */
    if (NT_SUCCESS(status) && size > file->size) status = STATUS_OBJECT_NAME_COLLISION;
    for (ULONG done = 0; NT_SUCCESS(status) && done < file->size; done += moved) {
        status = game_status(rgm_read(&import->Core, file, done, import->Bounce, GAME_CHUNK, &moved));
        if (NT_SUCCESS(status))
            status = RbtCowTransfer(RbtCowProfile, RbtCowOpWrite, handle, done, import->Bounce, moved);
    }
    if (NT_SUCCESS(status)) status = RbtCowTransfer(RbtCowProfile, RbtCowOpFlush, handle, 0, NULL, 0);
    if (NT_SUCCESS(status)) status = RbtCowSize(RbtCowProfile, handle, &size);
    return NT_SUCCESS(status) && size != file->size ? STATUS_FILE_CORRUPT_ERROR : status;
}

static NTSTATUS profile_file(PROFILE_IMPORT *import, const rgm_file *file, PUNICODE_STRING path)
{
    ULONG64 handle;
    NTSTATUS status = RbtCowOpen(RbtCowProfile, path, FILE_OPEN, &handle);
    if (status == STATUS_OBJECT_NAME_NOT_FOUND) {
        /* Claim the name first. The previous file is already durable. */
        status = profile_record(import, ProfileImporting, file->slot);
        if (NT_SUCCESS(status)) status = RbtCowOpen(RbtCowProfile, path, FILE_CREATE, &handle);
    } else if (import->Record.Slot != file->slot) {
        /* Also a directory, or a read-only file: neither was made here. */
        if (NT_SUCCESS(status)) status = RbtCowClose(RbtCowProfile, handle, status);
        else if (status == STATUS_FILE_IS_A_DIRECTORY || status == STATUS_ACCESS_DENIED) status = STATUS_SUCCESS;
        if (NT_SUCCESS(status)) ++import->Kept;
        return status;
    }
    if (!NT_SUCCESS(status)) return status;
    return RbtCowClose(RbtCowProfile, handle, profile_copy(import, handle, file));
}

static NTSTATUS profile_slots(PROFILE_IMPORT *import, ULONG kind)
{
    for (ULONG slot = 1; slot <= import->Core.slots; ++slot) {
        rgm_file file;
        UNICODE_STRING path;
        if (import->Core.index[slot].kind != kind) continue;
        NTSTATUS status = profile_path(import, slot, &file, &path);
        if (NT_SUCCESS(status))
            status = kind == RGM_FILE ? profile_file(import, &file, &path) :
                                        profile_directories(path.Buffer, path.Length / sizeof(WCHAR));
        if (!NT_SUCCESS(status)) {
            DbgPrint("RBT game media: old profile slot %lu: 0x%08lx\n", slot, (ULONG)status);
            return status;
        }
    }
    return STATUS_SUCCESS;
}

/* The directories of a new profile; see scripts/nt_game_media.py. */
static NTSTATUS profile_defaults(VOID)
{
    static const PCWSTR paths[] = {L"\\Documents", L"\\AppData\\Local", L"\\AppData\\Roaming", L"\\Temp"};
    NTSTATUS status = STATUS_SUCCESS;
    for (ULONG i = 0; NT_SUCCESS(status) && i < RTL_NUMBER_OF(paths); ++i)
        status = profile_directories(paths[i], (ULONG)wcslen(paths[i]));
    return status;
}

static NTSTATUS profile_run(PROFILE_IMPORT *import, ULONG64 source)
{
    PROFILE_RECORD *record = &import->Record;
    BOOLEAN resume = record->State == ProfileImporting && record->Source;
    NTSTATUS status = STATUS_SUCCESS;
    if (resume && record->Source != source) {
        /* The recorded slot would name some other file. */
        DbgPrint("RBT game media: the old profile changed during its import\n");
        return STATUS_FILE_CORRUPT_ERROR;
    }
    /* Validate all of it before changing anything. */
    if (source) status = profile_mount(import);
    if (NT_SUCCESS(status) && !resume) {
        record->Source = source;
        status = profile_record(import, ProfileImporting, 0);
    }
    if (!NT_SUCCESS(status)) return status;
    if (source) {
        /* Directories first, so that every file has its parent. */
        status = profile_slots(import, RGM_DIRECTORY);
        if (NT_SUCCESS(status)) status = profile_slots(import, RGM_FILE);
    } else {
        status = profile_defaults();
    }
    if (NT_SUCCESS(status)) status = profile_record(import, ProfileComplete, 0);
    if (!NT_SUCCESS(status)) return status;
    if (source) DbgPrint("RBT game media: imported the old profile into P:\n");
    if (import->Kept)
        DbgPrint("RBT game media: kept %lu files already on P:; the old profile still has its own\n", import->Kept);
    return STATUS_SUCCESS;
}

/* Once complete, an imported profile is never read again: from then on a file
 * missing from P: is one that the user deleted. If there was no old profile, one
 * that appears later is still imported, beside whatever P: holds by then. */
static NTSTATUS profile_import(PUCHAR bounce)
{
    PROFILE_IMPORT *import = ExAllocatePoolZero(NonPagedPool, sizeof(*import), GAME_TAG);
    if (!import) return STATUS_INSUFFICIENT_RESOURCES;
    import->Bounce = bounce;
    NTSTATUS status = RbtCowOpen(RbtCowHives, &profile_state, FILE_OPEN_IF, &import->State);
    if (NT_SUCCESS(status)) {
        status = profile_restore(import);
        BOOLEAN complete = import->Record.State == ProfileComplete;
        if (NT_SUCCESS(status) && !(complete && import->Record.Source)) {
            ULONG64 source;
            status = profile_scan(import, &source);
            if (NT_SUCCESS(status) && (source || !complete)) status = profile_run(import, source);
        }
        status = RbtCowClose(RbtCowHives, import->State, status);
    }
    if (import->Index) ExFreePoolWithTag(import->Index, GAME_TAG);
    ExFreePoolWithTag(import, GAME_TAG);
    if (!NT_SUCCESS(status)) DbgPrint("RBT game media: P: is not ready: 0x%08lx\n", (ULONG)status);
    return status;
}

/* The log needs its directory on P: too. If P: can't have it only the log is
 * lost, which is no reason to stop. */
static VOID profile_log_directory(VOID)
{
    WCHAR path[1 + RGM_LOG_PARENT];
    path[0] = L'\\';
    RtlCopyMemory(path + 1, rgm_log, RGM_LOG_PARENT * sizeof(WCHAR));
    NTSTATUS status = profile_directories(path, RTL_NUMBER_OF(path));
    if (!NT_SUCCESS(status)) DbgPrint("RBT game media: no log directory on P: (0x%08lx)\n", (ULONG)status);
}

/* ---- G: ---- */

static GAME_FILE *game_opened(GAME_VOLUME *volume, ULONG slot)
{
    for (PLIST_ENTRY link = volume->Files.Flink; link != &volume->Files; link = link->Flink) {
        GAME_FILE *fcb = CONTAINING_RECORD(link, GAME_FILE, Link);
        if (fcb->File.slot == slot) return fcb;
    }
    return NULL;
}

/* Copy to or from the requestor's buffer, which can vanish at any time. Shared
 * with cow_control.h. */
static DECLSPEC_NOINLINE NTSTATUS game_copy(PVOID to, PVOID from, ULONG length, BOOLEAN out, BOOLEAN probe)
{
    NTSTATUS status = STATUS_SUCCESS;
    _SEH2_TRY
    {
        if (probe && out) ProbeForWrite(to, length, 1);
        else if (probe) ProbeForRead(from, length, 1);
        RtlCopyMemory(to, from, length);
    }
    _SEH2_EXCEPT(EXCEPTION_EXECUTE_HANDLER)
    {
        status = _SEH2_GetExceptionCode();
    }
    _SEH2_END;
    return status;
}

static PUCHAR game_buffer(PIRP irp, PBOOLEAN probe)
{
    *probe = !irp->MdlAddress && irp->RequestorMode != KernelMode;
    return irp->MdlAddress ? MmGetSystemAddressForMdlSafe(irp->MdlAddress, NormalPagePriority) : irp->UserBuffer;
}

/* The directory slot and the path below it that an open asks for. */
static NTSTATUS game_path(GAME_VOLUME *volume, PFILE_OBJECT file, PULONG base, PUNICODE_STRING path)
{
    PFILE_OBJECT related = file->RelatedFileObject;
    *base = 0;
    *path = file->FileName;
    if (path->Length % sizeof(WCHAR)) return STATUS_OBJECT_NAME_INVALID;
    if (related) {
        if (related->DeviceObject != volume->Device || !related->FsContext ||
            (related->Flags & FO_CLEANUP_COMPLETE)) return STATUS_INVALID_HANDLE;
        if (path->Length && path->Buffer[0] == L'\\') return STATUS_OBJECT_PATH_SYNTAX_BAD;
        *base = ((GAME_FILE *)related->FsContext)->File.slot;
    } else if (path->Length && path->Buffer[0] == L'\\') {
        ++path->Buffer;
        path->Length -= sizeof(WCHAR);
    }
    return STATUS_SUCCESS;
}

/* Whether this create is for the private log. Only plain file opens qualify;
 * deleting, superseding and anything unusual is left to the normal checks of
 * this read-only volume, which refuse it. */
static BOOLEAN game_is_log(GAME_VOLUME *volume, PIO_STACK_LOCATION stack)
{
    ACCESS_MASK access = stack->Parameters.Create.SecurityContext->AccessState->OriginalDesiredAccess;
    ULONG options = stack->Parameters.Create.Options, disposition = options >> 24, base;
    UNICODE_STRING path;

    if (!volume->Core.log_parent) return FALSE;
    if ((access & ~(FILE_GENERIC_READ | FILE_GENERIC_WRITE)) ||
        disposition == FILE_SUPERSEDE || disposition > FILE_MAXIMUM_DISPOSITION ||
        (options & (FILE_DIRECTORY_FILE | FILE_DELETE_ON_CLOSE | FILE_OPEN_BY_FILE_ID)) ||
        stack->Parameters.Create.EaLength || (stack->Flags & SL_OPEN_TARGET_DIRECTORY)) return FALSE;
    if (!NT_SUCCESS(game_path(volume, stack->FileObject, &base, &path))) return FALSE;
    game_lock(&volume->Media);
    int matched = rgm_is_log(&volume->Core, base, path.Buffer, path.Length / sizeof(WCHAR));
    game_unlock(&volume->Media);
    return matched != 0;
}

/* Send the open to P:, by a fixed name and never the path it was given. For
 * IO_REPARSE the I/O manager takes the new name from the file object, forgets any
 * related file, and starts again from the root of the object namespace. */
static NTSTATUS game_redirect(PIO_STACK_LOCATION stack)
{
    static const WCHAR drive[] = L"\\??\\P:\\";
    const USHORT prefix = sizeof(drive) - sizeof(WCHAR), length = prefix + sizeof(rgm_log);
    PACCESS_STATE access = stack->Parameters.Create.SecurityContext->AccessState;
    PUNICODE_STRING name = &stack->FileObject->FileName;
    PUCHAR target = ExAllocatePoolWithTag(PagedPool, length, GAME_TAG);
    if (!target) return STATUS_INSUFFICIENT_RESOURCES;
    RtlCopyMemory(target, drive, prefix);
    RtlCopyMemory(target + prefix, rgm_log, sizeof(rgm_log));
    /* The I/O manager allocated the old name, and frees the new one the same way. */
    ExFreePoolWithTag(name->Buffer, 0);
    name->Buffer = (PWSTR)target;
    name->Length = name->MaximumLength = length;
    /* The secure open check on G: has moved the rights it granted out of
     * RemainingDesiredAccess. Ask for all of them again, because P: must make its
     * own check, which refuses a request for nothing. */
    access->RemainingDesiredAccess = access->OriginalDesiredAccess;
    access->PreviouslyGrantedAccess = 0;
    return STATUS_REPARSE;
}

static NTSTATUS game_create(GAME_VOLUME *volume, PIO_STACK_LOCATION stack, PULONG_PTR result)
{
    PFILE_OBJECT file = stack->FileObject;
    ACCESS_MASK access = stack->Parameters.Create.SecurityContext->AccessState->OriginalDesiredAccess;
    ULONG options = stack->Parameters.Create.Options, disposition = options >> 24, base;
    BOOLEAN overwrite = disposition == FILE_SUPERSEDE || disposition == FILE_OVERWRITE ||
                        disposition == FILE_OVERWRITE_IF;
    UNICODE_STRING path;

    if (disposition > FILE_MAXIMUM_DISPOSITION) return STATUS_INVALID_PARAMETER;
    if ((options & FILE_OPEN_BY_FILE_ID) || stack->Parameters.Create.EaLength ||
        (stack->Flags & SL_OPEN_TARGET_DIRECTORY)) return STATUS_NOT_SUPPORTED;
    if (access & ~(FILE_GENERIC_READ | FILE_GENERIC_EXECUTE)) {
        static ULONG g_den = 0;
        if (g_den++ < 30)
            DbgPrint("[G-DENY] acc=0x%08lx disp=%lu opt=0x%06lx name=%wZ\n",
                     (ULONG)access, disposition, options & 0xffffff, &file->FileName);
        return STATUS_ACCESS_DENIED;
    }
    if (options & FILE_DELETE_ON_CLOSE) return STATUS_MEDIA_WRITE_PROTECTED;
    NTSTATUS status = game_path(volume, file, &base, &path);
    if (!NT_SUCCESS(status)) return status;

    rgm_file found;
    rgm_name last;
    game_lock(&volume->Media);
    rgm_status walked = rgm_walk(&volume->Core, base, path.Buffer, path.Length / sizeof(WCHAR), &found, &last);
    game_unlock(&volume->Media);
    /* quiet G-OPEN trace while reading CRYLOG */
    if (walked == RGM_NOT_FOUND && disposition != FILE_OPEN && disposition != FILE_OVERWRITE)
        return STATUS_MEDIA_WRITE_PROTECTED;
    if (walked != RGM_OK) return game_status(walked);
    if (disposition == FILE_CREATE) return STATUS_OBJECT_NAME_COLLISION;
    if (found.kind == RGM_DIRECTORY) {
        if (options & FILE_NON_DIRECTORY_FILE) return STATUS_FILE_IS_A_DIRECTORY;
        if (overwrite) return STATUS_OBJECT_NAME_COLLISION;
    } else if (options & FILE_DIRECTORY_FILE) {
        return STATUS_NOT_A_DIRECTORY;
    }
    if (overwrite) return STATUS_MEDIA_WRITE_PROTECTED;

    GAME_FILE *fcb = game_opened(volume, found.slot);
    BOOLEAN allocated = !fcb;
    GAME_OPEN *open = ExAllocatePoolZero(PagedPool, sizeof(*open), GAME_TAG);
    if (allocated) fcb = ExAllocatePoolZero(NonPagedPool, sizeof(*fcb), GAME_TAG);
    status = STATUS_INSUFFICIENT_RESOURCES;
    if (!open || !fcb) goto fail;
    if (allocated) {
        fcb->Header.NodeByteSize = sizeof(*fcb);
        fcb->Header.Resource = &volume->Requests;
        fcb->Header.IsFastIoPossible = FastIoIsNotPossible;
        fcb->Header.AllocationSize.QuadPart = (LONGLONG)found.sectors * RGM_SECTOR;
        fcb->Header.FileSize.QuadPart = fcb->Header.ValidDataLength.QuadPart = found.size;
        fcb->File = found;
    }
    status = IoCheckShareAccess(access, stack->Parameters.Create.ShareAccess, file, &fcb->Shares, TRUE);
    if (!NT_SUCCESS(status)) goto fail;

    if (allocated) InsertTailList(&volume->Files, &fcb->Link);
    ++fcb->References;
    open->Access = access;
    file->FsContext = fcb;
    file->FsContext2 = open;
    if (fcb->File.kind == RGM_FILE) file->SectionObjectPointer = &fcb->Sections;
    *result = FILE_OPENED;
    return STATUS_SUCCESS;

fail:
    if (open) ExFreePoolWithTag(open, GAME_TAG);
    if (allocated && fcb) ExFreePoolWithTag(fcb, GAME_TAG);
    return status;
}

static VOID game_cleanup(PFILE_OBJECT file)
{
    GAME_FILE *fcb = file->FsContext;
    if (!fcb || (file->Flags & FO_CLEANUP_COMPLETE)) return;
    IoRemoveShareAccess(file, &fcb->Shares);
    file->Flags |= FO_CLEANUP_COMPLETE;
}

static VOID game_close(PFILE_OBJECT file)
{
    GAME_FILE *fcb = file->FsContext;
    if (!fcb) return;
    game_cleanup(file);
    ExFreePoolWithTag(file->FsContext2, GAME_TAG);
    file->FsContext = file->FsContext2 = NULL;
    file->SectionObjectPointer = NULL;
    if (--fcb->References) return;
    RemoveEntryList(&fcb->Link);
    ExFreePoolWithTag(fcb, GAME_TAG);
}

static NTSTATUS game_read(GAME_VOLUME *volume, GAME_FILE *fcb, LONGLONG offset, PVOID buffer,
                          ULONG length, PULONG done)
{
    rgm_u32 moved = 0;
    *done = 0;
    if (offset < 0) return STATUS_INVALID_PARAMETER;
    game_lock(&volume->Media);
    NTSTATUS status = game_status(rgm_read(&volume->Core, &fcb->File, offset, buffer, length, &moved));
    game_unlock(&volume->Media);
    *done = moved;
    return status;
}

static NTSTATUS game_transfer(GAME_VOLUME *volume, PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    GAME_FILE *fcb = file->FsContext;
    LONGLONG offset = stack->Parameters.Read.ByteOffset.QuadPart;
    ULONG length = stack->Parameters.Read.Length, done = 0;
    NTSTATUS status = STATUS_SUCCESS;
    BOOLEAN probe;

    if (fcb->File.kind != RGM_FILE) return STATUS_FILE_IS_A_DIRECTORY;
    if (stack->MajorFunction == IRP_MJ_WRITE) return STATUS_MEDIA_WRITE_PROTECTED;
    if (!(((GAME_OPEN *)file->FsContext2)->Access & FILE_READ_DATA)) return STATUS_ACCESS_DENIED;
    if (offset < 0 || offset > MAXLONGLONG - length) return STATUS_INVALID_PARAMETER;
    if (!length) return STATUS_SUCCESS;
    PUCHAR buffer = game_buffer(irp, &probe);
    if (!buffer) return irp->MdlAddress ? STATUS_INSUFFICIENT_RESOURCES : STATUS_ACCESS_VIOLATION;

    while (done < length) {
        ULONG part = min(length - done, GAME_CHUNK), moved;
        status = game_read(volume, fcb, offset + done, volume->Bounce, part, &moved);
        if (status == STATUS_END_OF_FILE && done) {
            status = STATUS_SUCCESS;
            break;
        }
        if (NT_SUCCESS(status)) status = game_copy(buffer + done, volume->Bounce, moved, TRUE, probe);
        if (!NT_SUCCESS(status)) {
            static ULONG g_rfail = 0;
            if (g_rfail++ < 15 && status != STATUS_END_OF_FILE)
                DbgPrint("[G-READ-FAIL] st=0x%08lx slot=%lu off=%lld len=%lu done=%lu\n",
                         (ULONG)status, (ULONG)fcb->File.slot, offset, length, done);
            return status;
        }
        done += moved;
        if (moved < part) break;
    }
    irp->IoStatus.Information = done;
    if ((file->Flags & FO_SYNCHRONOUS_IO) && !(irp->Flags & IRP_PAGING_IO))
        file->CurrentByteOffset.QuadPart = offset + done;
    return status;
}

static ULONG game_attributes(const rgm_file *file)
{
    return file->kind == RGM_DIRECTORY ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_READONLY;
}

static NTSTATUS game_query(PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    GAME_FILE *fcb = file->FsContext;
    ULONG attributes = game_attributes(&fcb->File), size;
    union {
        FILE_BASIC_INFORMATION Basic;
        FILE_STANDARD_INFORMATION Standard;
        FILE_NETWORK_OPEN_INFORMATION Network;
        FILE_ATTRIBUTE_TAG_INFORMATION Tag;
        FILE_POSITION_INFORMATION Position;
    } info;
    RtlZeroMemory(&info, sizeof(info));
    switch (stack->Parameters.QueryFile.FileInformationClass) {
    case FileBasicInformation:
        info.Basic.FileAttributes = attributes;
        size = sizeof(info.Basic);
        break;
    case FileStandardInformation:
        info.Standard.AllocationSize = fcb->Header.AllocationSize;
        info.Standard.EndOfFile = fcb->Header.FileSize;
        info.Standard.NumberOfLinks = 1;
        info.Standard.Directory = fcb->File.kind == RGM_DIRECTORY;
        size = sizeof(info.Standard);
        break;
    case FileNetworkOpenInformation:
        info.Network.AllocationSize = fcb->Header.AllocationSize;
        info.Network.EndOfFile = fcb->Header.FileSize;
        info.Network.FileAttributes = attributes;
        size = sizeof(info.Network);
        break;
    case FileAttributeTagInformation:
        info.Tag.FileAttributes = attributes;
        size = sizeof(info.Tag);
        break;
    case FilePositionInformation:
        info.Position.CurrentByteOffset = file->CurrentByteOffset;
        size = sizeof(info.Position);
        break;
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
    if (stack->Parameters.QueryFile.Length < size) return STATUS_INFO_LENGTH_MISMATCH;
    RtlCopyMemory(irp->AssociatedIrp.SystemBuffer, &info, size);
    irp->IoStatus.Information = size;
    return STATUS_SUCCESS;
}

/* Only the file object's own position can change. */
static NTSTATUS game_set(PIRP irp, PIO_STACK_LOCATION stack)
{
    FILE_INFORMATION_CLASS kind = stack->Parameters.SetFile.FileInformationClass;
    ULONG length = stack->Parameters.SetFile.Length;

    if (kind == FileDispositionInformation)
        return length < sizeof(FILE_DISPOSITION_INFORMATION) ? STATUS_INFO_LENGTH_MISMATCH :
                                                               STATUS_MEDIA_WRITE_PROTECTED;
    if (kind != FilePositionInformation && kind != FileAllocationInformation && kind != FileEndOfFileInformation)
        return STATUS_INVALID_INFO_CLASS;
    /* Each of these is a single LARGE_INTEGER. */
    if (length < sizeof(LARGE_INTEGER)) return STATUS_INFO_LENGTH_MISMATCH;
    LONGLONG size = ((PLARGE_INTEGER)irp->AssociatedIrp.SystemBuffer)->QuadPart;
    if (size < 0) return STATUS_INVALID_PARAMETER;
    if (kind != FilePositionInformation) return STATUS_MEDIA_WRITE_PROTECTED;
    stack->FileObject->CurrentByteOffset.QuadPart = size;
    return STATUS_SUCCESS;
}

static NTSTATUS game_enumerate(GAME_VOLUME *volume, PIRP irp, PIO_STACK_LOCATION stack)
{
    PFILE_OBJECT file = stack->FileObject;
    GAME_FILE *fcb = file->FsContext;
    GAME_OPEN *open = file->FsContext2;
    ULONG offset;
    if (fcb->File.kind != RGM_DIRECTORY || stack->MinorFunction != IRP_MN_QUERY_DIRECTORY)
        return STATUS_INVALID_DEVICE_REQUEST;
    switch (stack->Parameters.QueryDirectory.FileInformationClass) {
    case FileDirectoryInformation: offset = FIELD_OFFSET(FILE_DIRECTORY_INFORMATION, FileName); break;
    case FileFullDirectoryInformation: offset = FIELD_OFFSET(FILE_FULL_DIR_INFORMATION, FileName); break;
    case FileBothDirectoryInformation: offset = FIELD_OFFSET(FILE_BOTH_DIR_INFORMATION, FileName); break;
    default: return STATUS_INVALID_INFO_CLASS;
    }
    if (!open->Captured) {
        PUNICODE_STRING pattern = stack->Parameters.QueryDirectory.FileName;
        if (pattern && pattern->Length > sizeof(open->Chars)) return STATUS_OBJECT_NAME_INVALID;
        RtlInitEmptyUnicodeString(&open->Pattern, open->Chars, sizeof(open->Chars));
        if (pattern && pattern->Length) {
            static ULONG g_enum = 0;
            if (g_enum++ < 40)
                DbgPrint("[G-ENUM] slot=%lu pat=%wZ\n", (ULONG)fcb->File.slot, pattern);
            RtlCopyUnicodeString(&open->Pattern, pattern);
            open->Exact = !FsRtlDoesNameContainWildCards(&open->Pattern);
            /* The expression matcher folds only the name. */
            for (ULONG i = 0; !open->Exact && i < open->Pattern.Length / sizeof(WCHAR); ++i)
                open->Chars[i] = RtlUpcaseUnicodeChar(open->Chars[i]);
        }
        open->Captured = TRUE;
    }

    BOOLEAN first = !open->Returned || (stack->Flags & SL_RESTART_SCAN), probe;
    /* The root has no dot entries, and an exact name goes to the index. */
    ULONG next = !first ? open->Next : !fcb->File.slot || open->Exact ? 2 : 0;
    PFILE_BOTH_DIR_INFORMATION info = (PVOID)volume->Bounce;
    UNICODE_STRING name = {0, RGM_NAME * sizeof(WCHAR), (PWSTR)(volume->Bounce + offset)};
    rgm_file entry;
    for (;; ++next) {
        if (next < 2) {
            entry = fcb->File;
            name.Buffer[0] = name.Buffer[1] = L'.';
            name.Length = (USHORT)((next + 1) * sizeof(WCHAR));
        } else {
            rgm_u32 slot = next - 1;
            rgm_status status = RGM_NOT_FOUND;
            game_lock(&volume->Media);
            if (!open->Exact) status = rgm_next(&volume->Core, fcb->File.slot, &slot, &entry);
            else if (first) status = rgm_find(&volume->Core, fcb->File.slot, open->Chars,
                                              open->Pattern.Length / sizeof(WCHAR), &entry);
            if (status == RGM_OK) {
                name.Length = (USHORT)(volume->Core.slot.length * sizeof(WCHAR));
                RtlCopyMemory(name.Buffer, volume->Core.slot.name, name.Length);
            }
            game_unlock(&volume->Media);
            if (status == RGM_NOT_FOUND) return first ? STATUS_NO_SUCH_FILE : STATUS_NO_MORE_FILES;
            if (status != RGM_OK) return game_status(status);
            next = entry.slot + 1;
        }
        if (!open->Pattern.Length || open->Exact ||
            RtlIsNameInExpression(&open->Pattern, &name, TRUE, NULL)) break;
    }

    /* One result per request; the structures share the fixed fields. */
    ULONG used = offset + name.Length;
    if (stack->Parameters.QueryDirectory.Length < used) return STATUS_BUFFER_OVERFLOW;
    RtlZeroMemory(info, offset);
    info->FileIndex = next;
    info->FileAttributes = game_attributes(&entry);
    info->AllocationSize.QuadPart = (LONGLONG)entry.sectors * RGM_SECTOR;
    info->EndOfFile.QuadPart = entry.size;
    info->FileNameLength = name.Length;
    PUCHAR buffer = game_buffer(irp, &probe);
    if (!buffer) return irp->MdlAddress ? STATUS_INSUFFICIENT_RESOURCES : STATUS_ACCESS_VIOLATION;
    NTSTATUS status = game_copy(buffer, info, used, TRUE, probe);
    if (!NT_SUCCESS(status)) return status;
    open->Next = next + 1;
    open->Returned = TRUE;
    irp->IoStatus.Information = used;
    return STATUS_SUCCESS;
}

static NTSTATUS game_query_volume(GAME_VOLUME *volume, PIRP irp, PIO_STACK_LOCATION stack)
{
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;
    ULONG length = stack->Parameters.QueryVolume.Length;
    switch (stack->Parameters.QueryVolume.FsInformationClass) {
    case FileFsDeviceInformation: {
        PFILE_FS_DEVICE_INFORMATION info = buffer;
        if (length < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        info->DeviceType = FILE_DEVICE_DISK;
        info->Characteristics = volume->Device->Characteristics;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    case FileFsSizeInformation: {
        PFILE_FS_SIZE_INFORMATION info = buffer;
        if (length < sizeof(*info)) return STATUS_INFO_LENGTH_MISMATCH;
        info->TotalAllocationUnits.QuadPart = volume->Core.total - volume->Core.data;
        info->AvailableAllocationUnits.QuadPart = 0;
        info->SectorsPerAllocationUnit = 1;
        info->BytesPerSector = RGM_SECTOR;
        irp->IoStatus.Information = sizeof(*info);
        return STATUS_SUCCESS;
    }
    default:
        return STATUS_INVALID_INFO_CLASS;
    }
}

static NTSTATUS NTAPI game_dispatch(PDEVICE_OBJECT device, PIRP irp)
{
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(irp);
    GAME_VOLUME *volume = device->DeviceExtension;
    NTSTATUS status = STATUS_SUCCESS;
    irp->IoStatus.Information = 0;
    game_lock(&volume->Requests);
    switch (stack->MajorFunction) {
    case IRP_MJ_CREATE:
        if (game_is_log(volume, stack)) {
            status = game_redirect(stack);
            if (status == STATUS_REPARSE) irp->IoStatus.Information = IO_REPARSE;
        } else {
            status = game_create(volume, stack, &irp->IoStatus.Information);
        }
        break;
    case IRP_MJ_CLEANUP: game_cleanup(stack->FileObject); break;
    case IRP_MJ_CLOSE: game_close(stack->FileObject); break;
    case IRP_MJ_READ:
    case IRP_MJ_WRITE: status = game_transfer(volume, irp, stack); break;
    case IRP_MJ_QUERY_INFORMATION: status = game_query(irp, stack); break;
    case IRP_MJ_SET_INFORMATION: status = game_set(irp, stack); break;
    case IRP_MJ_DIRECTORY_CONTROL: status = game_enumerate(volume, irp, stack); break;
    case IRP_MJ_QUERY_VOLUME_INFORMATION: status = game_query_volume(volume, irp, stack); break;
    case IRP_MJ_FLUSH_BUFFERS: break; /* Nothing here is ever dirty. */
    default: status = STATUS_INVALID_DEVICE_REQUEST;
    }
    game_unlock(&volume->Requests);
    irp->IoStatus.Status = status;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

static VOID game_unmount(VOID)
{
    GAME_VOLUME *volume = game_volume;
    game_volume = NULL;
    if (volume->Index) ExFreePoolWithTag(volume->Index, GAME_TAG);
    if (volume->Bounce) ExFreePoolWithTag(volume->Bounce, GAME_TAG);
    ExDeleteResourceLite(&volume->Media);
    ExDeleteResourceLite(&volume->Requests);
    IoDeleteDevice(volume->Device);
}

/* On failure the caller unmounts game_volume if it is set. */
static NTSTATUS game_mount(PDRIVER_OBJECT driver, PUNICODE_STRING name)
{
    PDEVICE_OBJECT device;
    NTSTATUS status = IoCreateDevice(driver, sizeof(GAME_VOLUME), name, FILE_DEVICE_DISK_FILE_SYSTEM,
                                     FILE_DEVICE_SECURE_OPEN | FILE_READ_ONLY_DEVICE, FALSE, &device);
    if (!NT_SUCCESS(status)) return status;
    GAME_VOLUME *volume = device->DeviceExtension;
    volume->Device = device;
    InitializeListHead(&volume->Files);
    status = ExInitializeResourceLite(&volume->Requests);
    if (NT_SUCCESS(status)) {
        status = ExInitializeResourceLite(&volume->Media);
        if (!NT_SUCCESS(status)) ExDeleteResourceLite(&volume->Requests);
    }
    if (!NT_SUCCESS(status)) {
        IoDeleteDevice(device);
        return status;
    }
    game_volume = volume;

    rgm_u64 memory;
    status = game_status(rgm_probe(&volume->Core, NULL, game_sectors, game_flush, FALSE,
                                   RbtGameCapacity(FALSE), &memory));
    if (!NT_SUCCESS(status)) return status;
    volume->Index = ExAllocatePoolWithTag(PagedPool, (SIZE_T)memory, GAME_TAG);
    volume->Bounce = ExAllocatePoolWithTag(PagedPool, GAME_CHUNK, GAME_TAG);
    if (!volume->Index || !volume->Bounce) return STATUS_INSUFFICIENT_RESOURCES;
    return game_status(rgm_mount(&volume->Core, volume->Index));
}

static NTSTATUS NTAPI game_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    static const UCHAR requests[] = {IRP_MJ_CREATE, IRP_MJ_CLEANUP, IRP_MJ_CLOSE, IRP_MJ_READ, IRP_MJ_WRITE,
        IRP_MJ_QUERY_INFORMATION, IRP_MJ_SET_INFORMATION, IRP_MJ_DIRECTORY_CONTROL,
        IRP_MJ_QUERY_VOLUME_INFORMATION, IRP_MJ_FLUSH_BUFFERS};
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Device\\RbtGameInstall");
    UNICODE_STRING letter = RTL_CONSTANT_STRING(L"\\??\\G:");
    UNREFERENCED_PARAMETER(registryPath);
    driver->Flags |= DRVO_LEGACY_DRIVER;
    for (ULONG i = 0; i < RTL_NUMBER_OF(requests); ++i) driver->MajorFunction[requests[i]] = game_dispatch;
    NTSTATUS status = game_mount(driver, &name);
    /* Nobody can open G: yet, so its bounce buffer is free. */
    if (NT_SUCCESS(status)) status = profile_import(game_volume->Bounce);
    if (NT_SUCCESS(status)) {
        if (game_volume->Core.log_parent) profile_log_directory();
        status = IoCreateSymbolicLink(&letter, &name);
    }
    if (NT_SUCCESS(status)) IopReadyDeviceObjects(driver);
    else if (game_volume) game_unmount();
    return status;
}

/* Call this after cow_start, which provides P:, and before any application runs:
 * until it succeeds P: may be incomplete. It needs both P: and the hive volume. */
static BOOLEAN game_start(VOID)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Driver\\RbtGameMedia");
    NTSTATUS status = IoCreateDriver(&name, game_init);
    if (NT_SUCCESS(status)) DbgPrint("RBT game media: mounted G:\n");
    else DbgPrint("RBT game media: mount failed: 0x%08lx\n", (ULONG)status);
    return NT_SUCCESS(status);
}

/* A game file stays readable after its last handle closes: views keep the file
 * object, and demand paging can come much later. */
static GAME_FILE *game_readable(PFILE_OBJECT file)
{
    if (!game_volume || !file || file->DeviceObject != game_volume->Device) return NULL;
    GAME_FILE *fcb = file->FsContext;
    return fcb && fcb->File.kind == RGM_FILE &&
           (((GAME_OPEN *)file->FsContext2)->Access & FILE_READ_DATA) ? fcb : NULL;
}

/* The sectors of an installed file, relative to G:, which never change. Only for
 * a file still open for reading. */
BOOLEAN RbtInstallExtent(PFILE_OBJECT file, PLARGE_INTEGER size, PULONG lba)
{
    const GAME_FILE *fcb = game_readable(file);
    if (!fcb || (file->Flags & FO_CLEANUP_COMPLETE)) return FALSE;
    size->QuadPart = fcb->File.size;
    *lba = fcb->File.start;
    return TRUE;
}

BOOLEAN RbtGameFile(PFILE_OBJECT file)
{
    return game_readable(file) != NULL;
}

BOOLEAN RbtGameFileSize(PFILE_OBJECT file, PLARGE_INTEGER size)
{
    const GAME_FILE *fcb = game_readable(file);
    if (!fcb) return FALSE;
    size->QuadPart = fcb->File.size;
    return TRUE;
}

NTSTATUS RbtReadGameFile(PFILE_OBJECT file, LONGLONG offset, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb)
{
    GAME_FILE *fcb = game_readable(file);
    ULONG done = 0;
    iosb->Status = fcb ? game_read(game_volume, fcb, offset, buffer, length, &done) : STATUS_ACCESS_DENIED;
    iosb->Information = done;
    return iosb->Status;
}
