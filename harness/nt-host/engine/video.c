#include <ntoskrnl.h>
#include <ntddvdeo.h>

#define RBT_VIDEO_TAG 'vTbR'

typedef struct {
    VIDEO_MODE_INFORMATION Mode;
    ULONG Bytes;
    KGUARDED_MUTEX Lock;
    PVOID PhysDisp;
    PVIDEO_WIN32K_CALLOUT Callout;
    BOOLEAN ModeActive;
    PVOID Section;
    PVOID Base;
    ULONG_PTR MapRefs;
} RBT_VIDEO;

typedef struct {
    ULONG Width;
    ULONG Height;
    ULONG Stride;
    ULONG Bytes;
    PDEVICE_OBJECT *Adapter;
} RBT_VIDEO_SETTINGS;

/* IoCreateDriver calls the initializer synchronously without a context.
 * The single boot caller lends these settings only for that call. */
static const RBT_VIDEO_SETTINGS *video_boot_settings;

static NTSTATUS video_create_view(RBT_VIDEO *video)
{
    LARGE_INTEGER maximum;
    SIZE_T size = video->Bytes;
    PVOID section, base;

    maximum.QuadPart = size;
    NTSTATUS status = MmCreateSection(&section, SECTION_MAP_READ | SECTION_MAP_WRITE,
                                      NULL, &maximum, PAGE_READWRITE, SEC_COMMIT, NULL, NULL);
    if (!NT_SUCCESS(status)) return status;

    status = MmMapViewInSessionSpace(section, &base, &size);
    if (!NT_SUCCESS(status)) {
        ObDereferenceObject(section);
        return status;
    }

    video->Section = section;
    video->Base = base;
    return STATUS_SUCCESS;
}

static NTSTATUS video_map(RBT_VIDEO *video, PVOID requested, PVIDEO_MEMORY_INFORMATION info)
{
    if (requested) return STATUS_INVALID_PARAMETER;

    KeAcquireGuardedMutex(&video->Lock);
    NTSTATUS status = STATUS_SUCCESS;
    if (!video->ModeActive) status = STATUS_INVALID_DEVICE_STATE;
    else if (!video->Base) status = video_create_view(video);

    if (NT_SUCCESS(status)) {
        /* Old and new PDEVs can overlap during a mode switch. They both
         * use the same aperture until their last mapping is released. */
        ++video->MapRefs;
        RtlZeroMemory(info, sizeof(*info));
        info->VideoRamBase = info->FrameBufferBase = video->Base;
        info->VideoRamLength = info->FrameBufferLength = video->Bytes;
    }
    KeReleaseGuardedMutex(&video->Lock);
    return status;
}

static NTSTATUS video_unmap(RBT_VIDEO *video, PVOID requested)
{
    KeAcquireGuardedMutex(&video->Lock);
    NTSTATUS status = STATUS_SUCCESS;
    if (!requested || requested != video->Base) {
        status = STATUS_INVALID_PARAMETER;
    } else if (video->MapRefs > 1) {
        --video->MapRefs;
    } else {
        status = MmUnmapViewInSessionSpace(video->Base);
        if (NT_SUCCESS(status)) {
            ObDereferenceObject(video->Section);
            video->Section = video->Base = NULL;
            video->MapRefs = 0;
        }
    }
    KeReleaseGuardedMutex(&video->Lock);
    return status;
}

static NTSTATUS video_control(RBT_VIDEO *video, PIRP irp, PIO_STACK_LOCATION stack,
                              PULONG_PTR information)
{
    ULONG inBytes = stack->Parameters.DeviceIoControl.InputBufferLength;
    ULONG outBytes = stack->Parameters.DeviceIoControl.OutputBufferLength;
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;

    /* Eng issues kernel IRPs even in the context of a user thread. Do not
     * hand out session addresses or accept callback pointers from user mode. */
    if (irp->RequestorMode != KernelMode) return STATUS_ACCESS_DENIED;

    switch (stack->Parameters.DeviceIoControl.IoControlCode) {
    case IOCTL_VIDEO_INIT_WIN32K_CALLBACKS: {
        PVIDEO_WIN32K_CALLBACKS callbacks = buffer;
        if (inBytes < sizeof(*callbacks) || outBytes < sizeof(*callbacks)) {
            return STATUS_BUFFER_TOO_SMALL;
        }
        KeAcquireGuardedMutex(&video->Lock);
        video->PhysDisp = callbacks->PhysDisp;
        video->Callout = callbacks->Callout;
        /* No ACPI, physical PDO or dual-view flags on this legacy adapter. */
        RtlZeroMemory(callbacks, sizeof(*callbacks));
        callbacks->PhysDisp = video->PhysDisp;
        callbacks->Callout = video->Callout;
        KeReleaseGuardedMutex(&video->Lock);
        *information = sizeof(*callbacks);
        return STATUS_SUCCESS;
    }
    case IOCTL_VIDEO_ENUM_MONITOR_PDO: {
        PVIDEO_MONITOR_DEVICE monitors;
        if (outBytes < sizeof(monitors)) return STATUS_BUFFER_TOO_SMALL;
        /* Win32k frees the returned array; the empty list is one sentinel. */
        monitors = ExAllocatePoolZero(PagedPool, sizeof(*monitors), RBT_VIDEO_TAG);
        if (!monitors) return STATUS_INSUFFICIENT_RESOURCES;
        *(PVIDEO_MONITOR_DEVICE *)buffer = monitors;
        *information = sizeof(monitors);
        return STATUS_SUCCESS;
    }
    case IOCTL_VIDEO_QUERY_NUM_AVAIL_MODES: {
        PVIDEO_NUM_MODES modes = buffer;
        if (outBytes < sizeof(*modes)) return STATUS_BUFFER_TOO_SMALL;
        modes->NumModes = 1;
        modes->ModeInformationLength = sizeof(video->Mode);
        *information = sizeof(*modes);
        return STATUS_SUCCESS;
    }
    case IOCTL_VIDEO_QUERY_AVAIL_MODES:
        if (outBytes < sizeof(video->Mode)) return STATUS_BUFFER_TOO_SMALL;
        *(PVIDEO_MODE_INFORMATION)buffer = video->Mode;
        *information = sizeof(video->Mode);
        return STATUS_SUCCESS;

    case IOCTL_VIDEO_QUERY_COLOR_CAPABILITIES:
        return STATUS_NOT_SUPPORTED;

    case IOCTL_VIDEO_SET_CURRENT_MODE:
        if (inBytes < sizeof(VIDEO_MODE)) return STATUS_BUFFER_TOO_SMALL;
        if (((PVIDEO_MODE)buffer)->RequestedMode != video->Mode.ModeIndex) {
            return STATUS_INVALID_PARAMETER;
        }
        KeAcquireGuardedMutex(&video->Lock);
        video->ModeActive = TRUE;
        KeReleaseGuardedMutex(&video->Lock);
        return STATUS_SUCCESS;

    case IOCTL_VIDEO_RESET_DEVICE:
        /* DrvAssertMode(TRUE) will set the mode again without re-mapping. */
        KeAcquireGuardedMutex(&video->Lock);
        video->ModeActive = FALSE;
        KeReleaseGuardedMutex(&video->Lock);
        return STATUS_SUCCESS;

    case IOCTL_VIDEO_MAP_VIDEO_MEMORY: {
        if (inBytes < sizeof(VIDEO_MEMORY) || outBytes < sizeof(VIDEO_MEMORY_INFORMATION)) {
            return STATUS_BUFFER_TOO_SMALL;
        }
        NTSTATUS status = video_map(video, ((PVIDEO_MEMORY)buffer)->RequestedVirtualAddress,
                                    buffer);
        if (NT_SUCCESS(status)) *information = sizeof(VIDEO_MEMORY_INFORMATION);
        return status;
    }
    case IOCTL_VIDEO_UNMAP_VIDEO_MEMORY:
        if (inBytes < sizeof(VIDEO_MEMORY)) return STATUS_BUFFER_TOO_SMALL;
        return video_unmap(video, ((PVIDEO_MEMORY)buffer)->RequestedVirtualAddress);

    default:
        return STATUS_INVALID_DEVICE_REQUEST;
    }
}

static NTSTATUS NTAPI video_dispatch(PDEVICE_OBJECT device, PIRP irp)
{
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(irp);
    ULONG_PTR information = 0;
    NTSTATUS status = STATUS_SUCCESS;

    switch (stack->MajorFunction) {
    case IRP_MJ_CREATE:
        information = FILE_OPENED;
        break;

    case IRP_MJ_CLEANUP:
    case IRP_MJ_CLOSE:
        /* Surface mappings belong to framebuf, not the open handle. */
        break;

    case IRP_MJ_PNP:
        if (stack->MinorFunction == IRP_MN_QUERY_DEVICE_RELATIONS &&
            stack->Parameters.QueryDeviceRelations.Type == TargetDeviceRelation) {
            PDEVICE_RELATIONS relations = ExAllocatePoolZero(PagedPool, sizeof(*relations),
                                                               RBT_VIDEO_TAG);
            if (relations) {
                ObReferenceObject(device);
                relations->Count = 1;
                relations->Objects[0] = device;
                information = (ULONG_PTR)relations;
            } else {
                status = STATUS_INSUFFICIENT_RESOURCES;
            }
        } else {
            status = STATUS_NOT_SUPPORTED;
        }
        break;

    case IRP_MJ_DEVICE_CONTROL:
        status = video_control(device->DeviceExtension, irp, stack, &information);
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

static NTSTATUS NTAPI video_driver_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    UNICODE_STRING deviceName = RTL_CONSTANT_STRING(L"\\Device\\Video0");
    const RBT_VIDEO_SETTINGS *settings = video_boot_settings;
    PDEVICE_OBJECT device;
    UNREFERENCED_PARAMETER(registryPath);

    driver->Flags |= DRVO_LEGACY_DRIVER;
    driver->MajorFunction[IRP_MJ_CREATE] = video_dispatch;
    driver->MajorFunction[IRP_MJ_CLEANUP] = video_dispatch;
    driver->MajorFunction[IRP_MJ_CLOSE] = video_dispatch;
    driver->MajorFunction[IRP_MJ_DEVICE_CONTROL] = video_dispatch;
    driver->MajorFunction[IRP_MJ_PNP] = video_dispatch;

    NTSTATUS status = IoCreateDevice(driver, sizeof(RBT_VIDEO), &deviceName, FILE_DEVICE_VIDEO,
                                     FILE_DEVICE_SECURE_OPEN, FALSE, &device);
    if (!NT_SUCCESS(status)) return status;

    RBT_VIDEO *video = device->DeviceExtension;
    KeInitializeGuardedMutex(&video->Lock);
    video->Bytes = settings->Bytes;
    video->Mode = (VIDEO_MODE_INFORMATION){
        .Length = sizeof(video->Mode),
        .ModeIndex = 0,
        .VisScreenWidth = settings->Width,
        .VisScreenHeight = settings->Height,
        .ScreenStride = settings->Stride,
        .NumberOfPlanes = 1,
        .BitsPerPlane = 32,
        .Frequency = 60,
        .XMillimeter = (ULONG)((ULONGLONG)settings->Width * 254 / 960),
        .YMillimeter = (ULONG)((ULONGLONG)settings->Height * 254 / 960),
        .NumberRedBits = 8,
        .NumberGreenBits = 8,
        .NumberBlueBits = 8,
        .RedMask = 0x00ff0000,
        .GreenMask = 0x0000ff00,
        .BlueMask = 0x000000ff,
        .AttributeFlags = VIDEO_MODE_GRAPHICS | VIDEO_MODE_COLOR | VIDEO_MODE_NO_OFF_SCREEN,
        .VideoMemoryBitmapWidth = settings->Width,
        .VideoMemoryBitmapHeight = settings->Height,
    };
    IopReadyDeviceObjects(driver);
    if (settings->Adapter) {
        ObReferenceObject(device);
        *settings->Adapter = device;
    }
    return STATUS_SUCCESS;
}

BOOLEAN NTAPI RbtStartVideo(ULONG width, ULONG height, PDEVICE_OBJECT *adapter)
{
    UNICODE_STRING driverName = RTL_CONSTANT_STRING(L"\\Driver\\RbtVideo");
    ASSERT(KeGetCurrentIrql() == PASSIVE_LEVEL);

    /* framebuf consumes a signed stride; the IOCTL lengths are ULONGs. */
    if (!width || !height || width > MAXLONG / sizeof(ULONG)) return FALSE;
    ULONG stride = width * sizeof(ULONG);
    ULONGLONG bytes = (ULONGLONG)stride * height;
    if (adapter && bytes < 6u * 1024u * 1024u)
        bytes = 6u * 1024u * 1024u;
    if (bytes > MAXULONG) return FALSE;

    const RBT_VIDEO_SETTINGS settings = {width, height, stride, (ULONG)bytes, adapter};
    video_boot_settings = &settings;
    NTSTATUS status = IoCreateDriver(&driverName, video_driver_init);
    video_boot_settings = NULL;
    if (!NT_SUCCESS(status)) {
        DbgPrint("RBT video: driver creation failed: 0x%08lx\n", (ULONG)status);
        return FALSE;
    }
    return TRUE;
}

extern BOOLEAN NTAPI RbtPresentSection(PVOID);

BOOLEAN NTAPI RbtPresentVideo(PDEVICE_OBJECT device)
{
    if (device->DriverObject->DriverInit != video_driver_init) return FALSE;
    RBT_VIDEO *video = device->DeviceExtension;
    KeAcquireGuardedMutex(&video->Lock);
    BOOLEAN ok = video->ModeActive && video->Base && RbtPresentSection(video->Section);
    KeReleaseGuardedMutex(&video->Lock);
    return ok;
}

/* The caller holds a device reference and inspects the borrowed pointer in
 * session context while the surface is live, serialized with its final unmap. */
BOOLEAN NTAPI RbtVideoSurface(PDEVICE_OBJECT device, PVOID *base, PULONG bytes)
{
    *base = NULL;
    *bytes = 0;
    if (device->DriverObject->DriverInit != video_driver_init) return FALSE;

    RBT_VIDEO *video = device->DeviceExtension;
    KeAcquireGuardedMutex(&video->Lock);
    *base = video->Base;
    if (*base) *bytes = video->Bytes;
    KeReleaseGuardedMutex(&video->Lock);
    return *base != NULL;
}
