#include <ntoskrnl.h>
#include <ntdddisk.h>
#include "disk.h"

#define RBT_DISK_DESCRIBE 0x3d400000u
#define RBT_DISK_MAX_SECTORS (1u << 20)
#define RBT_DISK_SECTOR_SIZE 512u
#define RBT_DISK_GRANT ((PUCHAR)(ULONG_PTR)0x8000035000ULL)

/* Private game media, which is only ever read. The profile is where P: used to
 * be, and is now just the source of game_volume.h's import. Every LBA or count is
 * validated before it is ORed in. */
#define RBT_INSTALL_READ 0x3d500000u /* | (count - 1), LBA in the grant */
#define RBT_PROFILE_READ 0x3d600000u
#define RBT_INSTALL_CAPACITY 0x3d900000u
#define RBT_PROFILE_CAPACITY 0x3d900001u
#define RBT_INSTALL_MAX_SECTORS 0x7fffffffu
#define RBT_PROFILE_MAX_SECTORS 262144u
#define RBT_INSTALL_BATCH 8u /* One grant page. */

/* If the pager offers windows, one read of 9..64 sectors is staged there and
 * then collected a grant page at a time. Each command takes its LBA in the
 * grant. Any other disk command in between discards what is left. */
#define RBT_INSTALL_WINDOW_QUERY 0x3d900040u
#define RBT_INSTALL_WINDOW 64u
#define RBT_INSTALL_START 0x3d580000u /* | total; yields the first page */
#define RBT_INSTALL_CONTINUE 0x3d540000u /* | sectors left; yields the next page */

extern LONG64 RbtCall(ULONG);

typedef struct {
    KGUARDED_MUTEX IoLock;
    KMUTEX ProofLock;
    ULONG Sectors; /* Visible sectors; the next LBA is reserved. */
    ULONG Read, Write, Flush;
    ULONG InstallSectors, ProfileSectors; /* Zero if absent. */
    BOOLEAN InstallWindow; /* The pager offers windowed installation reads. */
} RBT_DISK;

/* Set once at driver init. Game media shares this disk's grant and IoLock. */
static RBT_DISK *game_disk;

static LONGLONG disk_length(const RBT_DISK *disk)
{
    return (LONGLONG)disk->Sectors * RBT_DISK_SECTOR_SIZE;
}

static NTSTATUS disk_transfer(RBT_DISK *disk, PIRP irp, PIO_STACK_LOCATION stack,
                              PULONG_PTR information)
{
    BOOLEAN write = stack->MajorFunction == IRP_MJ_WRITE;
    LONGLONG offset = write ? stack->Parameters.Write.ByteOffset.QuadPart :
                             stack->Parameters.Read.ByteOffset.QuadPart;
    ULONG length = write ? stack->Parameters.Write.Length : stack->Parameters.Read.Length;
    LONGLONG end = disk_length(disk);

    /* Only the private kernel file objects marked by RbtDiskProof can
     * address the reserved sector, and they can address nothing else. */
    if (irp->RequestorMode == KernelMode && stack->FileObject &&
        stack->FileObject->FsContext == disk) {
        if (offset != end || length != RBT_DISK_SECTOR_SIZE) return STATUS_INVALID_PARAMETER;
    } else if (offset < 0 || offset > end || length > end - offset ||
               ((offset | length) & (RBT_DISK_SECTOR_SIZE - 1))) {
        return STATUS_INVALID_PARAMETER;
    }
    if (!length) return STATUS_SUCCESS;

    PUCHAR buffer = irp->AssociatedIrp.SystemBuffer;
    if (irp->MdlAddress) {
        /* vfatfs builds partial I/O with an MDL even on a buffered disk. */
        if (MmGetMdlByteCount(irp->MdlAddress) < length) return STATUS_INVALID_PARAMETER;
        buffer = MmGetSystemAddressForMdlSafe(irp->MdlAddress, NormalPagePriority);
        if (!buffer) return STATUS_INSUFFICIENT_RESOURCES;
    }
    if (!buffer) return STATUS_INVALID_PARAMETER;

    ULONG lba = (ULONG)(offset / RBT_DISK_SECTOR_SIZE);
    ULONG command = write ? disk->Write : disk->Read;
    NTSTATUS status = STATUS_SUCCESS;
    KeAcquireGuardedMutex(&disk->IoLock);
    for (ULONG done = 0; done < length; done += RBT_DISK_SECTOR_SIZE, ++lba) {
        if (write) RtlCopyMemory(RBT_DISK_GRANT, buffer + done, RBT_DISK_SECTOR_SIZE);
        if (RbtCall(command | lba)) {
            status = STATUS_IO_DEVICE_ERROR;
            break;
        }
        if (!write) RtlCopyMemory(buffer + done, RBT_DISK_GRANT, RBT_DISK_SECTOR_SIZE);
    }
    KeReleaseGuardedMutex(&disk->IoLock);
    if (NT_SUCCESS(status)) *information = length;
    return status;
}

static NTSTATUS disk_flush(RBT_DISK *disk)
{
    KeAcquireGuardedMutex(&disk->IoLock);
    LONG64 result = RbtCall(disk->Flush);
    KeReleaseGuardedMutex(&disk->IoLock);
    return result ? STATUS_IO_DEVICE_ERROR : STATUS_SUCCESS;
}

/* Zero means absent. An error or an impossible size does not. */
static BOOLEAN media_capacity(ULONG query, ULONG limit, PULONG capacity)
{
    LONG64 sectors = RbtCall(query);
    if (sectors < 0 || sectors > limit) {
        DbgPrint("RBT disk: invalid game media capacity\n");
        return FALSE;
    }
    *capacity = (ULONG)sectors;
    return TRUE;
}

/* Capacity in 512-byte sectors, or zero if absent. FALSE is installation. */
ULONG RbtGameCapacity(BOOLEAN profile)
{
    if (!game_disk) return 0;
    return profile ? game_disk->ProfileSectors : game_disk->InstallSectors;
}

/* Any write is refused. bytes must be resident kernel memory: it is copied under
 * IoLock, where a page fault serviced by RbtDisk would deadlock. Call at
 * IRQL <= APC_LEVEL. */
NTSTATUS RbtGameTransfer(BOOLEAN profile, BOOLEAN write, ULONG lba, ULONG count, PVOID bytes)
{
    ULONG capacity = RbtGameCapacity(profile);
    if (!capacity) return STATUS_NO_MEDIA_IN_DEVICE;
    if (write) return STATUS_MEDIA_WRITE_PROTECTED;
    if (lba > capacity || count > capacity - lba) return STATUS_INVALID_PARAMETER;
    if (!count) return STATUS_SUCCESS;
    if (!bytes) return STATUS_INVALID_PARAMETER;

    PUCHAR buffer = bytes;
    NTSTATUS status = STATUS_SUCCESS;
    ULONG staged = 0; /* Sectors of the current window not yet collected. */
    KeAcquireGuardedMutex(&game_disk->IoLock);
    while (count) {
        ULONG batch = profile ? 1 : min(staged ? staged : count, RBT_INSTALL_BATCH);
        ULONG length = batch * RBT_DISK_SECTOR_SIZE;
        ULONG command;
        if (profile) {
            command = RBT_PROFILE_READ | lba;
        } else {
            if (staged) {
                command = RBT_INSTALL_CONTINUE | staged;
                staged -= batch;
            } else if (game_disk->InstallWindow && count > RBT_INSTALL_BATCH) {
                ULONG total = min(count, RBT_INSTALL_WINDOW);
                command = RBT_INSTALL_START | total;
                staged = total - batch;
            } else {
                command = RBT_INSTALL_READ | (batch - 1);
            }
            *(volatile ULONG *)RBT_DISK_GRANT = lba;
        }
        if (RbtCall(command)) {
            status = STATUS_IO_DEVICE_ERROR;
            break;
        }
        RtlCopyMemory(buffer, RBT_DISK_GRANT, length);
        buffer += length;
        lba += batch;
        count -= batch;
    }
    KeReleaseGuardedMutex(&game_disk->IoLock);
    return status;
}

static NTSTATUS disk_control(const RBT_DISK *disk, PIRP irp, PIO_STACK_LOCATION stack,
                             PULONG_PTR information)
{
    ULONG length = stack->Parameters.DeviceIoControl.OutputBufferLength;
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;

    switch (stack->Parameters.DeviceIoControl.IoControlCode) {
    case IOCTL_DISK_GET_DRIVE_GEOMETRY: {
        PDISK_GEOMETRY geometry = buffer;
        if (length < sizeof(*geometry)) return STATUS_BUFFER_TOO_SMALL;
        /* Logical geometry for a flat LBA device, with no rounded-up sectors. */
        *geometry = (DISK_GEOMETRY){
            .Cylinders.QuadPart = disk->Sectors,
            .MediaType = FixedMedia,
            .TracksPerCylinder = 1,
            .SectorsPerTrack = 1,
            .BytesPerSector = RBT_DISK_SECTOR_SIZE,
        };
        *information = sizeof(*geometry);
        return STATUS_SUCCESS;
    }
    case IOCTL_DISK_GET_PARTITION_INFO: {
        PPARTITION_INFORMATION partition = buffer;
        if (length < sizeof(*partition)) return STATUS_BUFFER_TOO_SMALL;
        /* This device presents the entire FAT16 volume, not an MBR disk. */
        RtlZeroMemory(partition, sizeof(*partition));
        partition->PartitionLength.QuadPart = disk_length(disk);
        partition->PartitionNumber = 1;
        partition->PartitionType = PARTITION_FAT_16;
        partition->RecognizedPartition = TRUE;
        *information = sizeof(*partition);
        return STATUS_SUCCESS;
    }
    case IOCTL_DISK_GET_LENGTH_INFO: {
        PGET_LENGTH_INFORMATION size = buffer;
        if (length < sizeof(*size)) return STATUS_BUFFER_TOO_SMALL;
        size->Length.QuadPart = disk_length(disk);
        *information = sizeof(*size);
        return STATUS_SUCCESS;
    }
    case IOCTL_DISK_CHECK_VERIFY:
        /* The private backing is fixed for the lifetime of this device. */
        if (length) {
            if (length < sizeof(ULONG)) return STATUS_BUFFER_TOO_SMALL;
            *(PULONG)buffer = 0;
            *information = sizeof(ULONG);
        }
        return STATUS_SUCCESS;

    case IOCTL_DISK_IS_WRITABLE:
        return STATUS_SUCCESS;

    default:
        return STATUS_INVALID_DEVICE_REQUEST;
    }
}

static NTSTATUS NTAPI disk_dispatch(PDEVICE_OBJECT device, PIRP irp)
{
    RBT_DISK *disk = device->DeviceExtension;
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(irp);
    ULONG_PTR information = 0;
    NTSTATUS status = STATUS_SUCCESS;

    switch (stack->MajorFunction) {
    case IRP_MJ_CREATE:
        if (irp->RequestorMode != KernelMode) status = STATUS_ACCESS_DENIED;
        else if (stack->FileObject->FileName.Length || stack->FileObject->RelatedFileObject)
            status = STATUS_OBJECT_NAME_NOT_FOUND;
        else if ((stack->Parameters.Create.Options >> 24) != FILE_OPEN ||
                 (stack->Parameters.Create.Options & (FILE_DIRECTORY_FILE | FILE_DELETE_ON_CLOSE)))
            status = STATUS_INVALID_PARAMETER;
        else information = FILE_OPENED;
        break;

    case IRP_MJ_CLEANUP:
    case IRP_MJ_CLOSE:
        break;

    case IRP_MJ_READ:
    case IRP_MJ_WRITE:
        status = disk_transfer(disk, irp, stack, &information);
        break;

    case IRP_MJ_FLUSH_BUFFERS:
    case IRP_MJ_SHUTDOWN:
        status = disk_flush(disk);
        break;

    case IRP_MJ_DEVICE_CONTROL:
        status = disk_control(disk, irp, stack, &information);
        break;

    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }

    irp->IoStatus.Status = status;
    irp->IoStatus.Information = information;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

static NTSTATUS NTAPI disk_driver_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(RBT_DISK_NAME);
    PDEVICE_OBJECT device;
    UNREFERENCED_PARAMETER(registryPath);

    /* Resolve once per connection; a restarted domain negotiates again. */
    if (RbtCall(RBT_DISK_DESCRIBE) != 1 ||
        RbtCall(RBT_DISK_DESCRIBE | 1) != RBT_DISK_SECTOR_SIZE ||
        RbtCall(RBT_DISK_DESCRIBE | 3) != 15)
        return STATUS_NOT_SUPPORTED;
    ULONG selector[4], seen = 0;
    for (ULONG i = 0; i < RTL_NUMBER_OF(selector); ++i) {
        LONG64 slot = RbtCall(RBT_DISK_DESCRIBE | (4 + i));
        if (slot < 0 || slot > 3 || (seen & (1u << slot))) return STATUS_INVALID_PARAMETER;
        seen |= 1u << slot;
        selector[i] = 0x3d000000u | ((ULONG)slot << 20);
    }
    LONG64 sectors = RbtCall(selector[0]);
    if (sectors != RbtCall(RBT_DISK_DESCRIBE | 2)) return STATUS_INVALID_PARAMETER;
    if (sectors < 2 || sectors > RBT_DISK_MAX_SECTORS) return STATUS_INVALID_PARAMETER;
    ULONG install, profile;
    if (!media_capacity(RBT_INSTALL_CAPACITY, RBT_INSTALL_MAX_SECTORS, &install) ||
        !media_capacity(RBT_PROFILE_CAPACITY, RBT_PROFILE_MAX_SECTORS, &profile)) return STATUS_INVALID_PARAMETER;
    /* Any other answer, such as an older pager's zero, means short reads only. */
    BOOLEAN window = install && RbtCall(RBT_INSTALL_WINDOW_QUERY) == RBT_INSTALL_WINDOW;

    driver->Flags |= DRVO_LEGACY_DRIVER;
    driver->MajorFunction[IRP_MJ_CREATE] = disk_dispatch;
    driver->MajorFunction[IRP_MJ_CLEANUP] = disk_dispatch;
    driver->MajorFunction[IRP_MJ_CLOSE] = disk_dispatch;
    driver->MajorFunction[IRP_MJ_READ] = disk_dispatch;
    driver->MajorFunction[IRP_MJ_WRITE] = disk_dispatch;
    driver->MajorFunction[IRP_MJ_FLUSH_BUFFERS] = disk_dispatch;
    driver->MajorFunction[IRP_MJ_SHUTDOWN] = disk_dispatch;
    driver->MajorFunction[IRP_MJ_DEVICE_CONTROL] = disk_dispatch;

    NTSTATUS status = IoCreateDevice(driver, sizeof(RBT_DISK), &name, FILE_DEVICE_DISK,
                                     FILE_DEVICE_SECURE_OPEN, FALSE, &device);
    if (!NT_SUCCESS(status)) return status;

    RBT_DISK *disk = device->DeviceExtension;
    KeInitializeGuardedMutex(&disk->IoLock);
    KeInitializeMutex(&disk->ProofLock, 0);
    disk->Sectors = (ULONG)sectors - 1;
    disk->Read = selector[1];
    disk->Write = selector[2];
    disk->Flush = selector[3];
    disk->InstallSectors = install;
    disk->ProfileSectors = profile;
    disk->InstallWindow = window;
    game_disk = disk;
    device->SectorSize = RBT_DISK_SECTOR_SIZE;
    device->Flags |= DO_BUFFERED_IO;
    IopReadyDeviceObjects(driver);
    return STATUS_SUCCESS;
}

BOOLEAN NTAPI RbtStartDisk(VOID)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Driver\\RbtDisk");
    ASSERT(KeGetCurrentIrql() == PASSIVE_LEVEL);

    NTSTATUS status = IoCreateDriver(&name, disk_driver_init);
    if (!NT_SUCCESS(status) && status != STATUS_NO_MEDIA_IN_DEVICE)
        DbgPrint("RBT disk: driver creation failed: 0x%08lx\n", (ULONG)status);
    return NT_SUCCESS(status);
}

typedef struct {
    HANDLE Handle;
    PFILE_OBJECT File;
} RBT_DISK_OPEN;

static BOOLEAN disk_open(RBT_DISK_OPEN *open)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(RBT_DISK_NAME);
    OBJECT_ATTRIBUTES attributes;
    IO_STATUS_BLOCK iosb;
    InitializeObjectAttributes(&attributes, &name, OBJ_KERNEL_HANDLE | OBJ_CASE_INSENSITIVE,
                               NULL, NULL);

    HANDLE handle;
    /* Metadata-only access selects a direct device open, even once FAT is
     * mounted. Data requests below are lower IRPs, not filesystem requests. */
    NTSTATUS status = ZwOpenFile(&handle, SYNCHRONIZE, &attributes, &iosb,
                                 FILE_SHARE_READ | FILE_SHARE_WRITE, FILE_SYNCHRONOUS_IO_NONALERT);
    if (!NT_SUCCESS(status)) {
        DbgPrint("RBT disk proof: open failed: 0x%08lx\n", (ULONG)status);
        return FALSE;
    }

    PFILE_OBJECT file;
    status = ObReferenceObjectByHandle(handle, 0, IoFileObjectType, KernelMode,
                                       (PVOID *)&file, NULL);
    if (!NT_SUCCESS(status)) {
        ZwClose(handle);
        DbgPrint("RBT disk proof: reference failed: 0x%08lx\n", (ULONG)status);
        return FALSE;
    }
    *open = (RBT_DISK_OPEN){handle, file};
    return TRUE;
}

static BOOLEAN disk_close(RBT_DISK_OPEN *open)
{
    NTSTATUS status = ZwClose(open->Handle);
    ObDereferenceObject(open->File);
    if (!NT_SUCCESS(status))
        DbgPrint("RBT disk proof: close failed: 0x%08lx\n", (ULONG)status);
    return NT_SUCCESS(status);
}

static BOOLEAN disk_proof_io(PFILE_OBJECT file, ULONG major, LONGLONG offset, PVOID buffer,
                             NTSTATUS expected)
{
    KEVENT event;
    IO_STATUS_BLOCK iosb;
    LARGE_INTEGER start = {.QuadPart = offset};
    ULONG length = major == IRP_MJ_FLUSH_BUFFERS ? 0 : RBT_DISK_SECTOR_SIZE;
    KeInitializeEvent(&event, NotificationEvent, FALSE);
    PIRP irp = IoBuildSynchronousFsdRequest(major, file->DeviceObject, buffer, length,
                                           &start, &event, &iosb);
    if (!irp) return FALSE;

    IoGetNextIrpStackLocation(irp)->FileObject = file;
    NTSTATUS status = IoCallDriver(file->DeviceObject, irp);
    if (NT_SUCCESS(status)) {
        KeWaitForSingleObject(&event, Executive, KernelMode, FALSE, NULL);
        status = iosb.Status;
        if (NT_SUCCESS(status) && iosb.Information != length) {
            DbgPrint("RBT disk proof: short IRP %lu\n", major);
            return FALSE;
        }
    }
    if (status != expected)
        DbgPrint("RBT disk proof: IRP %lu returned 0x%08lx, expected 0x%08lx\n",
                 major, (ULONG)status, (ULONG)expected);
    return status == expected;
}

BOOLEAN NTAPI RbtDiskProof(VOID)
{
    RBT_DISK_OPEN test, recovery;
    UCHAR original[RBT_DISK_SECTOR_SIZE], sector[RBT_DISK_SECTOR_SIZE];
    UCHAR prefix[] = "RBT disk proof";
    BOOLEAN result = FALSE;
    ULONG volumeId = 0;
    ASSERT(KeGetCurrentIrql() == PASSIVE_LEVEL);

    if (!disk_open(&test)) return FALSE;
    RBT_DISK *disk = test.File->DeviceObject->DeviceExtension;
    LONGLONG reserved = disk_length(disk);
    KeWaitForSingleObject(&disk->ProofLock, Executive, KernelMode, FALSE, NULL);

    /* Keep an independent handle only for recovery if close/reopen fails. */
    if (!disk_open(&recovery)) goto close_test;
    recovery.File->FsContext = disk;
    if (!disk_proof_io(recovery.File, IRP_MJ_READ, reserved, original, STATUS_SUCCESS) ||
        !disk_proof_io(test.File, IRP_MJ_READ, reserved - RBT_DISK_SECTOR_SIZE, sector,
                       STATUS_SUCCESS) ||
        !disk_proof_io(test.File, IRP_MJ_READ, reserved, sector, STATUS_INVALID_PARAMETER) ||
        !disk_proof_io(test.File, IRP_MJ_WRITE, reserved, original, STATUS_INVALID_PARAMETER))
        goto close_recovery;

    if (!disk_proof_io(test.File, IRP_MJ_READ, 0, sector, STATUS_SUCCESS))
        goto close_recovery;
    /* FAT16 extended BPB serial number, unaligned at byte 39. */
    RtlCopyMemory(&volumeId, sector + 39, sizeof(volumeId));
    if (RtlEqualMemory(original, prefix, sizeof(prefix))) prefix[0] ^= 1;
    RtlCopyMemory(sector, original, sizeof(sector));
    RtlCopyMemory(sector, prefix, sizeof(prefix));
    test.File->FsContext = disk;
    result = disk_proof_io(test.File, IRP_MJ_WRITE, reserved, sector, STATUS_SUCCESS) &&
             disk_proof_io(test.File, IRP_MJ_FLUSH_BUFFERS, 0, NULL, STATUS_SUCCESS);
    result = disk_close(&test) && result;
    test.Handle = NULL;
    if (result && disk_open(&test)) {
        test.File->FsContext = disk;
        result = disk_proof_io(test.File, IRP_MJ_READ, reserved, sector, STATUS_SUCCESS) &&
                 RtlEqualMemory(sector, prefix, sizeof(prefix)) &&
                 RtlEqualMemory(sector + sizeof(prefix), original + sizeof(prefix),
                                sizeof(sector) - sizeof(prefix));
    } else {
        result = FALSE;
    }

    BOOLEAN restored = disk_proof_io(recovery.File, IRP_MJ_WRITE, reserved, original, STATUS_SUCCESS);
    restored = disk_proof_io(recovery.File, IRP_MJ_FLUSH_BUFFERS, 0, NULL, STATUS_SUCCESS) && restored;
    restored = disk_proof_io(recovery.File, IRP_MJ_READ, reserved, sector, STATUS_SUCCESS) &&
               RtlEqualMemory(sector, original, sizeof(sector)) && restored;
    result = restored && result;

close_recovery:
    result = disk_close(&recovery) && result;
close_test:
    if (test.Handle) result = disk_close(&test) && result;
    KeReleaseMutex(&disk->ProofLock, FALSE);
    if (!result) DbgPrint("RBT disk proof: failed\n");
    else DbgPrint("RBT disk proof PASS id=%08lx marker=%c\n", volumeId, original[12]);
    return result;
}
