#include <ntoskrnl.h>
#include "null.inc"

static BOOLEAN io_status(PCSTR operation, NTSTATUS actual, NTSTATUS expected)
{
    if (actual == expected) return TRUE;
    DbgPrint("RBT I/O proof: %s returned 0x%08lx, expected 0x%08lx\n",
             operation, (ULONG)actual, (ULONG)expected);
    return FALSE;
}

static NTSTATUS open_null(POBJECT_ATTRIBUTES attributes, PHANDLE file)
{
    IO_STATUS_BLOCK iosb;
    return ZwOpenFile(file, FILE_READ_DATA | SYNCHRONIZE, attributes, &iosb,
                      FILE_SHARE_READ, FILE_SYNCHRONOUS_IO_NONALERT);
}

static BOOLEAN prove_null_io(POBJECT_ATTRIBUTES attributes)
{
    HANDLE file;
    IO_STATUS_BLOCK iosb;
    FILE_STANDARD_INFORMATION info;
    NTSTATUS status = open_null(attributes, &file);
    if (!io_status("open Null", status, STATUS_SUCCESS)) return FALSE;

    /* Null has no FastIoQueryStandardInfo. This goes through an ordinary
     * buffered query IRP, in addition to the create and close IRPs. */
    status = ZwQueryInformationFile(file, &iosb, &info, sizeof(info), FileStandardInformation);
    BOOLEAN result = io_status("query Null", status, STATUS_SUCCESS);
    if (result && (iosb.Information != sizeof(info) || info.NumberOfLinks != 1 ||
                   info.EndOfFile.QuadPart || info.Directory)) {
        DbgPrint("RBT I/O proof: unexpected Null file information\n");
        result = FALSE;
    }
    return io_status("close Null", ZwClose(file), STATUS_SUCCESS) && result;
}

BOOLEAN NTAPI RbtProveIo(VOID)
{
    UNICODE_STRING driverName = RTL_CONSTANT_STRING(L"\\Driver\\Null");
    UNICODE_STRING deviceName = RTL_CONSTANT_STRING(L"\\Device\\Null");
    OBJECT_ATTRIBUTES attributes;
    PDRIVER_OBJECT driver;
    HANDLE file;

    NTSTATUS status = IoCreateDriver(&driverName, RbtNullDriverEntry);
    if (!io_status("create Null driver", status, STATUS_SUCCESS)) return FALSE;
    status = ObReferenceObjectByName(&driverName, OBJ_CASE_INSENSITIVE, NULL, 0,
                                     IoDriverObjectType, KernelMode, NULL, (PVOID *)&driver);
    if (!io_status("reference Null driver", status, STATUS_SUCCESS)) return FALSE;

    /* The image loader would set this for the non-WDM Null driver. It
     * is explicitly unloaded, not recursively on deletion of its last device. */
    driver->Flags |= DRVO_LEGACY_DRIVER;
    IopReadyDeviceObjects(driver);
    InitializeObjectAttributes(&attributes, &deviceName, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE,
                               NULL, NULL);
    BOOLEAN result = prove_null_io(&attributes);

    driver->DriverUnload(driver);
    ObMakeTemporaryObject(driver);
    IoDeleteDriver(driver);
    ObDereferenceObject(driver);

    status = open_null(&attributes, &file);
    if (NT_SUCCESS(status)) ZwClose(file);
    return io_status("open removed Null", status, STATUS_OBJECT_NAME_NOT_FOUND) && result;
}
