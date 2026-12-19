#include <ntoskrnl.h>
#include "host.h"

extern VOID NTAPI IopInitLookasideLists(VOID);
extern BOOLEAN NTAPI IopCreateObjectTypes(VOID);
extern NTSTATUS NTAPI IopInvalidDeviceRequest(PDEVICE_OBJECT DeviceObject, PIRP Irp);

static PDRIVER_OBJECT CreateVideoDriver(VOID)
{
    const ULONG Size = sizeof(DRIVER_OBJECT) + sizeof(EXTENDED_DRIVER_EXTENSION);
    OBJECT_ATTRIBUTES Attributes;
    PDRIVER_OBJECT Driver;
    PEXTENDED_DRIVER_EXTENSION Extension;
    HANDLE Handle;
    NTSTATUS Status;
    ULONG Major;

    /* IoCreateDriver always names the driver. Allocate the same typed object
     * here without registering a driver name or running the service loader. */
    InitializeObjectAttributes(&Attributes, NULL, OBJ_KERNEL_HANDLE, NULL, NULL);
    Status = ObCreateObject(KernelMode, IoDriverObjectType, &Attributes,
                            KernelMode, NULL, Size, 0, 0, (PVOID *)&Driver);
    if (!NT_SUCCESS(Status))
        return NULL;

    RtlZeroMemory(Driver, Size);
    Driver->Type = IO_TYPE_DRIVER;
    Driver->Size = sizeof(*Driver);
    Driver->Flags = DRVO_BUILTIN_DRIVER | DRVO_LEGACY_DRIVER;
    Extension = (PEXTENDED_DRIVER_EXTENSION)(Driver + 1);
    Extension->DriverObject = Driver;
    Driver->DriverExtension = (PDRIVER_EXTENSION)Extension;
    for (Major = 0; Major <= IRP_MJ_MAXIMUM_FUNCTION; ++Major)
        Driver->MajorFunction[Major] = IopInvalidDeviceRequest;
    fb_device_init_driver(Driver);

    /* Keep one pointer reference, not a namespace entry or an open handle. */
    Status = ObInsertObject(Driver, NULL, FILE_READ_DATA, 1, NULL, &Handle);
    if (!NT_SUCCESS(Status))
        return NULL;
    ObCloseHandle(Handle, KernelMode);
    return Driver;
}

BOOLEAN NTAPI RbtInitIo(VOID)
{
    IopInitLookasideLists();
    return IopCreateObjectTypes();
}

/* Called once after Win32k engine initialization in this private kernel. */
PDEVICE_OBJECT NTAPI RbtVideoDevice(PVOID Base, SIZE_T Bytes)
{
    const struct fb_grant Grant = {
        .base = Base, .length = Bytes,
        .width = 640, .height = 480, .stride = 2560, .refresh_hz = 60,
        .bits_per_pixel = 32,
    };
    PDRIVER_OBJECT Driver;
    PDEVICE_OBJECT Device;
    NTSTATUS Status;

    Driver = CreateVideoDriver();
    if (!Driver)
        return NULL;

    Status = fb_device_create(Driver, &Grant, &Device);
    if (NT_SUCCESS(Status))
        IopReadyDeviceObjects(Driver);

    /* A successfully created device holds its own driver reference. */
    ObDereferenceObject(Driver);
    return Device;
}
