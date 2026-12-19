#include "host.h"

static NTSTATUS complete(PIRP irp, NTSTATUS status, ULONG_PTR done)
{
    irp->IoStatus.Status = status;
    irp->IoStatus.Information = done;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

static NTSTATUS NTAPI device_control(PDEVICE_OBJECT device, PIRP irp)
{
    ULONG_PTR done = 0;
    NTSTATUS status = STATUS_ACCESS_DENIED;
    if (irp->RequestorMode == KernelMode) {
        const IO_STACK_LOCATION *stack = IoGetCurrentIrpStackLocation(irp);
        status = fb_aperture_control(device->DeviceExtension,
                                     stack->Parameters.DeviceIoControl.IoControlCode,
                                     irp->AssociatedIrp.SystemBuffer,
                                     stack->Parameters.DeviceIoControl.InputBufferLength,
                                     stack->Parameters.DeviceIoControl.OutputBufferLength, &done);
    }
    return complete(irp, status, done);
}

VOID fb_device_init_driver(PDRIVER_OBJECT driver)
{
    driver->MajorFunction[IRP_MJ_DEVICE_CONTROL] = device_control;
}

NTSTATUS fb_device_create(PDRIVER_OBJECT driver, const struct fb_grant *grant,
                          PDEVICE_OBJECT *out)
{
    *out = NULL;

    PDEVICE_OBJECT device;
    NTSTATUS status = IoCreateDevice(driver, sizeof(struct fb_aperture), NULL,
                                     FILE_DEVICE_VIDEO, FILE_DEVICE_SECURE_OPEN, FALSE, &device);
    if (!NT_SUCCESS(status))
        return status;

    status = fb_aperture_init(device->DeviceExtension, grant);
    if (!NT_SUCCESS(status)) {
        IoDeleteDevice(device);
        return status;
    }
    *out = device;
    return STATUS_SUCCESS;
}

VOID fb_device_destroy(PDEVICE_OBJECT device)
{
    PDRIVER_OBJECT driver = device->DriverObject;
    /* IoDeleteDevice may release the device's driver reference before returning. */
    ObReferenceObject(driver);
    IoDeleteDevice(device);
    ObDereferenceObject(driver);
}

BOOLEAN fb_device_frame(PDEVICE_OBJECT device, struct fb_frame *frame)
{
    return fb_aperture_frame(device->DeviceExtension, frame);
}
