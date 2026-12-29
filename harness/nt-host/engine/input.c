#include <ntoskrnl.h>
#include <ntddkbd.h>
#include <ntddmou.h>
#include "input.h"
#include "wave.h"

#define RBT_KEY_PACKETS 256
#define RBT_POINTER_PACKETS 128
#define RBT_KEY_CODES 256
#define RBT_WHEEL_DELTA 120

/* Values not identical to their set-1 make code. Keep E0/E1 in the high
 * byte here and put it in Flags (not MakeCode) on the class wire. */
static const USHORT key_scan[RBT_KEY_CODES] = {
    [86] = 0x56,                          /* ISO key beside left Shift */
    [87] = 0x57, [88] = 0x58,             /* F11/F12 */
    [96] = 0xe01c, [97] = 0xe01d, [98] = 0xe035,
    [99] = 0xe037, [100] = 0xe038,        /* Print Screen, right Alt */
    [102] = 0xe047, [103] = 0xe048, [104] = 0xe049, [105] = 0xe04b,
    [106] = 0xe04d, [107] = 0xe04f, [108] = 0xe050, [109] = 0xe051,
    [110] = 0xe052, [111] = 0xe053,
    [113] = 0xe020, [114] = 0xe02e, [115] = 0xe030,
    [116] = 0xe05e, [117] = 0x75,        /* Power, keypad equals */
    [119] = 0xe11d,                      /* Pause, a make-only key */
    [125] = 0xe05b, [126] = 0xe05c, [127] = 0xe05d,
    [128] = 0xe068, [140] = 0xe021, [142] = 0xe05f, [143] = 0xe063,
    [155] = 0xe06c, [156] = 0xe066, [157] = 0xe06b,
    [158] = 0xe06a, [159] = 0xe069,
    [163] = 0xe019, [164] = 0xe022, [165] = 0xe010, [166] = 0xe024,
    [172] = 0xe032, [173] = 0xe067,
    [183] = 0x64, [184] = 0x65, [185] = 0x66, [186] = 0x67,
    [187] = 0x68, [188] = 0x69, [189] = 0x6a, [190] = 0x6b,
    [191] = 0x6c, [192] = 0x6d, [193] = 0x6e, [194] = 0x76,
    [217] = 0xe065,
};

static const USHORT button_down[] = {
    MOUSE_LEFT_BUTTON_DOWN, MOUSE_RIGHT_BUTTON_DOWN, MOUSE_MIDDLE_BUTTON_DOWN,
    MOUSE_BUTTON_4_DOWN, MOUSE_BUTTON_5_DOWN,
};

static const KEYBOARD_ATTRIBUTES keyboard_attributes = {
    .KeyboardIdentifier = {4, 0},  /* Enhanced PC/AT keyboard, set 1 packets */
    .NumberOfFunctionKeys = 12,
    .NumberOfIndicators = 3,
    .NumberOfKeysTotal = 102,
    .InputDataQueueLength = RBT_KEY_PACKETS * sizeof(KEYBOARD_INPUT_DATA),
    .KeyRepeatMinimum = {0, 2, 250},
    .KeyRepeatMaximum = {0, 30, 1000},
};

static const struct {
    USHORT NumberOfIndicatorKeys;
    INDICATOR_LIST IndicatorList[3];
} indicator_translation = {3, {
    {0x3a, KEYBOARD_CAPS_LOCK_ON},
    {0x45, KEYBOARD_NUM_LOCK_ON},
    {0x46, KEYBOARD_SCROLL_LOCK_ON},
}};

static const MOUSE_ATTRIBUTES mouse_attributes = {
    .MouseIdentifier = WHEELMOUSE_HID_HARDWARE | HORIZONTAL_WHEEL_PRESENT,
    .NumberOfButtons = RTL_NUMBER_OF(button_down),
    .InputDataQueueLength = RBT_POINTER_PACKETS * sizeof(MOUSE_INPUT_DATA),
};

typedef struct RBT_INPUT RBT_INPUT;
typedef struct {
    RBT_INPUT *Input;
    PUCHAR Packets;
    ULONG PacketSize;
    ULONG Capacity;
    /* Owner, Pending and the queue/held state all share the cancel lock.
     * Settings and focus are changed under that same lock. */
    PFILE_OBJECT Owner;
    PIRP Pending;
    ULONG Head;
    ULONG Count;
    ULONG HeldCount;
    ULONG Held[RBT_KEY_CODES / 32];
} RBT_INPUT_PORT;

struct RBT_INPUT {
    RBT_INPUT_PORT *Keyboard;
    RBT_INPUT_PORT *Pointer;
    ULONG Width;
    ULONG Height;
    BOOLEAN Focused;
    KEYBOARD_INDICATOR_PARAMETERS Indicators;
    KEYBOARD_TYPEMATIC_PARAMETERS Typematic;
    KEYBOARD_INPUT_DATA KeyPackets[RBT_KEY_PACKETS];
    MOUSE_INPUT_DATA PointerPackets[RBT_POINTER_PACKETS];
};

static NTSTATUS input_complete(PIRP irp, NTSTATUS status, ULONG_PTR bytes)
{
    irp->IoStatus.Status = status;
    irp->IoStatus.Information = bytes;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

static VOID NTAPI input_cancel(PDEVICE_OBJECT device, PIRP irp)
{
    RBT_INPUT_PORT *port = device->DeviceExtension;
    ASSERT(port->Pending == irp);
    port->Pending = NULL;
    IoReleaseCancelSpinLock(irp->CancelIrql);
    input_complete(irp, STATUS_CANCELLED, 0);
}

/* Called with the cancel lock held. IoCancelIrp clears its routine and
 * enters input_cancel with the lock still held, so the two paths cannot
 * both take this IRP. Complete outside the lock. */
static PIRP input_take_read(RBT_INPUT_PORT *port)
{
    PIRP irp = port->Pending;
    if (irp) {
        PDRIVER_CANCEL cancel = IoSetCancelRoutine(irp, NULL);
        ASSERT(cancel == input_cancel);
        (VOID)cancel;
        port->Pending = NULL;
    }
    return irp;
}

static VOID input_enqueue(RBT_INPUT_PORT *port, const VOID *packet)
{
    ASSERT(port->Count < port->Capacity);
    ULONG tail = (port->Head + port->Count) & (port->Capacity - 1);
    RtlCopyMemory(port->Packets + tail * port->PacketSize, packet, port->PacketSize);
    ++port->Count;
}

static ULONG input_dequeue(RBT_INPUT_PORT *port, PIRP irp, ULONG length)
{
    ULONG count = min(length / port->PacketSize, port->Count);
    ULONG first = min(count, port->Capacity - port->Head);
    ULONG firstBytes = first * port->PacketSize;
    ULONG bytes = count * port->PacketSize;
    PUCHAR buffer = irp->AssociatedIrp.SystemBuffer;

    RtlCopyMemory(buffer, port->Packets + port->Head * port->PacketSize, firstBytes);
    if (count > first) RtlCopyMemory(buffer + firstBytes, port->Packets, bytes - firstBytes);
    port->Head = (port->Head + count) & (port->Capacity - 1);
    port->Count -= count;
    return bytes;
}

static NTSTATUS input_read(RBT_INPUT_PORT *port, PIRP irp, PIO_STACK_LOCATION stack)
{
    KIRQL irql;
    ULONG bytes = 0;
    ULONG length = stack->Parameters.Read.Length;
    NTSTATUS status;

    if (length < port->PacketSize) return input_complete(irp, STATUS_BUFFER_TOO_SMALL, 0);

    IoAcquireCancelSpinLock(&irql);
    if (port->Owner != stack->FileObject) status = STATUS_FILE_CLOSED;
    else if (irp->Cancel) status = STATUS_CANCELLED;
    else if (port->Pending) status = STATUS_DEVICE_BUSY;
    else if (port->Count) {
        bytes = input_dequeue(port, irp, length);
        status = STATUS_SUCCESS;
    } else {
        IoMarkIrpPending(irp);
        port->Pending = irp;
        IoSetCancelRoutine(irp, input_cancel);
        status = STATUS_PENDING;
    }
    IoReleaseCancelSpinLock(irql);

    if (status == STATUS_PENDING) return status;
    return input_complete(irp, status, bytes);
}

static NTSTATUS input_query(PVOID buffer, ULONG size, const VOID *value, ULONG length,
                            PULONG_PTR information)
{
    if (size < length) return STATUS_BUFFER_TOO_SMALL;
    RtlCopyMemory(buffer, value, length);
    *information = length;
    return STATUS_SUCCESS;
}

static NTSTATUS input_control(RBT_INPUT_PORT *port, PIRP irp, PIO_STACK_LOCATION stack,
                              PULONG_PTR information)
{
    ULONG code = stack->Parameters.DeviceIoControl.IoControlCode;
    ULONG inBytes = stack->Parameters.DeviceIoControl.InputBufferLength;
    ULONG outBytes = stack->Parameters.DeviceIoControl.OutputBufferLength;
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;
    RBT_INPUT *input = port->Input;

    if (port != input->Keyboard) {
        if (code != IOCTL_MOUSE_QUERY_ATTRIBUTES) return STATUS_INVALID_DEVICE_REQUEST;
        return input_query(buffer, outBytes, &mouse_attributes, sizeof(mouse_attributes), information);
    }

    switch (code) {
    case IOCTL_KEYBOARD_QUERY_ATTRIBUTES:
        return input_query(buffer, outBytes, &keyboard_attributes, sizeof(keyboard_attributes), information);
    case IOCTL_KEYBOARD_QUERY_INDICATOR_TRANSLATION:
        return input_query(buffer, outBytes, &indicator_translation, sizeof(indicator_translation), information);
    case IOCTL_KEYBOARD_QUERY_INDICATORS:
        return input_query(buffer, outBytes, &input->Indicators, sizeof(input->Indicators), information);
    case IOCTL_KEYBOARD_QUERY_TYPEMATIC:
        return input_query(buffer, outBytes, &input->Typematic, sizeof(input->Typematic), information);
    case IOCTL_KEYBOARD_SET_INDICATORS: {
        const KEYBOARD_INDICATOR_PARAMETERS *value = buffer;
        if (inBytes < sizeof(*value)) return STATUS_BUFFER_TOO_SMALL;
        if (value->UnitId || (value->LedFlags & ~(KEYBOARD_CAPS_LOCK_ON | KEYBOARD_NUM_LOCK_ON |
                                                KEYBOARD_SCROLL_LOCK_ON))) return STATUS_INVALID_PARAMETER;
        input->Indicators = *value;
        return STATUS_SUCCESS;
    }
    case IOCTL_KEYBOARD_SET_TYPEMATIC: {
        const KEYBOARD_TYPEMATIC_PARAMETERS *value = buffer;
        if (inBytes < sizeof(*value)) return STATUS_BUFFER_TOO_SMALL;
        if (value->UnitId || value->Rate < keyboard_attributes.KeyRepeatMinimum.Rate ||
            value->Rate > keyboard_attributes.KeyRepeatMaximum.Rate ||
            value->Delay < keyboard_attributes.KeyRepeatMinimum.Delay ||
            value->Delay > keyboard_attributes.KeyRepeatMaximum.Delay) return STATUS_INVALID_PARAMETER;
        /* The source supplies repeat packets, and the surface protocol has
         * no typematic/LED outputs. Keep the requested NT settings. */
        input->Typematic = *value;
        return STATUS_SUCCESS;
    }
    default:
        return STATUS_INVALID_DEVICE_REQUEST;
    }
}

static NTSTATUS NTAPI input_dispatch(PDEVICE_OBJECT device, PIRP irp)
{
    RBT_INPUT_PORT *port = device->DeviceExtension;
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(irp);
    PFILE_OBJECT file = stack->FileObject;
    ULONG_PTR information = 0;
    PIRP cancelled = NULL;
    KIRQL irql;
    NTSTATUS status = STATUS_SUCCESS;

    /* A single trusted consumer per class stream: Win32k reads this, not
     * programs opening the class device in their own context. */
    switch (stack->MajorFunction) {
    case IRP_MJ_CREATE:
        if (irp->RequestorMode != KernelMode) return input_complete(irp, STATUS_ACCESS_DENIED, 0);
        if (file->FileName.Length) return input_complete(irp, STATUS_OBJECT_NAME_NOT_FOUND, 0);
        IoAcquireCancelSpinLock(&irql);
        if (port->Owner) status = STATUS_SHARING_VIOLATION;
        else {
            port->Owner = file;
            information = FILE_OPENED;
        }
        IoReleaseCancelSpinLock(irql);
        break;
    case IRP_MJ_READ:
        return input_read(port, irp, stack);
    case IRP_MJ_DEVICE_CONTROL:
        IoAcquireCancelSpinLock(&irql);
        if (port->Owner != file) status = STATUS_FILE_CLOSED;
        else status = input_control(port, irp, stack, &information);
        IoReleaseCancelSpinLock(irql);
        break;
    case IRP_MJ_CLEANUP:
        IoAcquireCancelSpinLock(&irql);
        if (port->Owner == file) {
            cancelled = input_take_read(port);
            port->Owner = NULL;
            port->Head = port->Count = port->HeldCount = 0;
            RtlZeroMemory(port->Held, sizeof(port->Held));
        }
        IoReleaseCancelSpinLock(irql);
        if (cancelled) input_complete(cancelled, STATUS_CANCELLED, 0);
        break;
    case IRP_MJ_CLOSE:
        break;
    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }
    return input_complete(irp, status, information);
}

static NTSTATUS input_create_port(PDRIVER_OBJECT driver, PUNICODE_STRING name, DEVICE_TYPE type,
                                  RBT_INPUT *input, PVOID packets, ULONG size, ULONG capacity,
                                  PDEVICE_OBJECT *device)
{
    NTSTATUS status = IoCreateDevice(driver, sizeof(RBT_INPUT_PORT), name, type,
                                     FILE_DEVICE_SECURE_OPEN, FALSE, device);
    if (!NT_SUCCESS(status)) return status;

    RBT_INPUT_PORT *port = (*device)->DeviceExtension;
    port->Input = input;
    port->Packets = packets;
    port->PacketSize = size;
    port->Capacity = capacity;
    (*device)->Flags |= DO_BUFFERED_IO;
    return STATUS_SUCCESS;
}

static NTSTATUS NTAPI input_driver_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    UNICODE_STRING keyboardName = RTL_CONSTANT_STRING(DD_KEYBOARD_DEVICE_NAME_U L"0");
    UNICODE_STRING pointerName = RTL_CONSTANT_STRING(DD_MOUSE_DEVICE_NAME_U L"0");
    PDEVICE_OBJECT keyboard, pointer;
    PVOID context;
    UNREFERENCED_PARAMETER(registryPath);

    driver->Flags |= DRVO_LEGACY_DRIVER;
    driver->MajorFunction[IRP_MJ_CREATE] = input_dispatch;
    driver->MajorFunction[IRP_MJ_READ] = input_dispatch;
    driver->MajorFunction[IRP_MJ_DEVICE_CONTROL] = input_dispatch;
    driver->MajorFunction[IRP_MJ_CLEANUP] = input_dispatch;
    driver->MajorFunction[IRP_MJ_CLOSE] = input_dispatch;

    NTSTATUS status = IoAllocateDriverObjectExtension(driver, driver, sizeof(RBT_INPUT), &context);
    if (!NT_SUCCESS(status)) return status;
    RBT_INPUT *input = context;
    input->Typematic = (KEYBOARD_TYPEMATIC_PARAMETERS){0, 30, 250};

    status = input_create_port(driver, &keyboardName, FILE_DEVICE_KEYBOARD, input, input->KeyPackets,
                               sizeof(input->KeyPackets[0]), RBT_KEY_PACKETS, &keyboard);
    if (!NT_SUCCESS(status)) return status;
    status = input_create_port(driver, &pointerName, FILE_DEVICE_MOUSE, input, input->PointerPackets,
                               sizeof(input->PointerPackets[0]), RBT_POINTER_PACKETS, &pointer);
    if (!NT_SUCCESS(status)) {
        IoDeleteDevice(keyboard);
        return status;
    }
    input->Keyboard = keyboard->DeviceExtension;
    input->Pointer = pointer->DeviceExtension;
    return STATUS_SUCCESS;
}

/* \\.\RbtMouse: relative motion for an external program's foreground window.
 * It is independent of the class devices above.
 *
 * METHOD_BUFFERED, FILE_ANY_ACCESS. Lengths not listed must be zero.
 * ACQUIRE: input is the 8-byte HWND. Makes this file the exclusive owner.
 * POLL:    output is LONG dx, dy since the last poll. Any failure to prove
 *          that the window is still entitled to them ends the acquisition.
 * RELEASE: ends the acquisition. */
#define IOCTL_RBT_MOUSE_ACQUIRE 0x222080u
#define IOCTL_RBT_MOUSE_POLL    0x222084u
#define IOCTL_RBT_MOUSE_RELEASE 0x222088u

/* RBT applies these to the active root only. */
#define RBT_MOUSE_STAGE   0x32000000u /* | surface >> 16 */
#define RBT_MOUSE_ACQUIRE 0x32010000u /* | surface & 0xffff */
#define RBT_MOUSE_POLL    0x32020000u
#define RBT_MOUSE_RELEASE 0x32030000u
#define RBT_MOUSE_MOTION  0x10000000  /* | dx | dy << 14, both signed 14-bit */
#define RBT_MOUSE_MAX_ROOT 4095u

extern LONG64 RbtCall(ULONG);
extern BOOLEAN RbtExternalProcess(PEPROCESS process);

/* RbtRootlessResolveInput in rootless.c, published by pack.py. */
typedef BOOLEAN (NTAPI *RL_RESOLVE_INPUT)(ULONG_PTR, PEPROCESS, ULONG, PULONG);
#define RBT_MOUSE_RESOLVE (*(RL_RESOLVE_INPUT const *)0x8000e00230ULL)

/* Lock covers everything here and the wire. It is taken before win32k's USER
 * lock, and nothing that holds USER calls this driver. Each open file holds a
 * reference to its creating process in FsContext until close. */
typedef struct {
    KMUTEX Lock;
    PFILE_OBJECT Owner;
    ULONG_PTR Window;
    ULONG Surface; /* The window's GPU grant when it was acquired. */
} RBT_MOUSE;

/* Is this the current process's own window, in the foreground, with the GPU
 * grant that its root already holds? */
static NTSTATUS mouse_resolve(ULONG_PTR window, PULONG surface)
{
    PEPROCESS process = PsGetCurrentProcess();
    ULONG_PTR root = process->Pcb.DirectoryTableBase[0];

    if (KeIsAttachedProcess() || !root || root > RBT_MOUSE_MAX_ROOT || PspIsProcessExiting(process) ||
        !RBT_MOUSE_RESOLVE(window, process, (ULONG)root, surface)) return STATUS_ACCESS_DENIED;
    return STATUS_SUCCESS;
}

static LONG mouse_axis(ULONG bits)
{
    return (LONG)((bits & 0x3fff) ^ 0x2000) - 0x2000;
}

static BOOLEAN mouse_motion(PLONG motion)
{
    LONG64 result = RbtCall(RBT_MOUSE_POLL);
    if ((result & ~0x0fffffffLL) != RBT_MOUSE_MOTION) return FALSE;
    motion[0] = mouse_axis((ULONG)result);
    motion[1] = mouse_axis((ULONG)result >> 14);
    return TRUE;
}

/* The claim is gone whatever RBT answers. It refuses if it ended the capture
 * first, or if the active root does not hold it. */
static BOOLEAN mouse_drop(RBT_MOUSE *mouse)
{
    mouse->Owner = NULL;
    mouse->Window = 0;
    mouse->Surface = 0;
    return RbtCall(RBT_MOUSE_RELEASE) == 1;
}

static NTSTATUS mouse_acquire(RBT_MOUSE *mouse, PFILE_OBJECT file, ULONG_PTR window)
{
    ULONG surface;
    LONG stale[2];

    /* As in wave.c, a duplicated handle can delay cleanup past its creator's
     * exit. RBT ends that root's capture itself, and refuses ours until then. */
    if (mouse->Owner && mouse->Owner != file &&
        !PspIsProcessExiting((PEPROCESS)mouse->Owner->FsContext)) return STATUS_SHARING_VIOLATION;
    if (mouse->Owner) (VOID)mouse_drop(mouse);

    NTSTATUS status = mouse_resolve(window, &surface);
    if (!NT_SUCCESS(status)) return status;
    /* A pager without this service answers 1 to any word it doesn't know, so
     * only a well-formed poll proves the capture. */
    if (RbtCall(RBT_MOUSE_STAGE | (surface >> 16)) != 1 ||
        RbtCall(RBT_MOUSE_ACQUIRE | (surface & 0xffff)) != 1 || !mouse_motion(stale)) {
        (VOID)mouse_drop(mouse);
        return STATUS_DEVICE_NOT_READY;
    }
    mouse->Owner = file;
    mouse->Window = window;
    mouse->Surface = surface;
    return STATUS_SUCCESS;
}

static NTSTATUS mouse_poll(RBT_MOUSE *mouse, PLONG motion)
{
    ULONG surface;
    /* Check the window after reading, so that motion read while it was losing
     * the foreground is discarded. */
    if (mouse_motion(motion) && NT_SUCCESS(mouse_resolve(mouse->Window, &surface)) &&
        surface == mouse->Surface) return STATUS_SUCCESS;
    (VOID)mouse_drop(mouse);
    return STATUS_DEVICE_NOT_CONNECTED;
}

static NTSTATUS mouse_create(PIO_STACK_LOCATION stack, PULONG_PTR information)
{
    PFILE_OBJECT file = stack->FileObject;
    PEPROCESS process = PsGetCurrentProcess();
    ULONG options = stack->Parameters.Create.Options;

    if (!RbtExternalProcess(process)) return STATUS_ACCESS_DENIED;
    if (file->FileName.Length || file->RelatedFileObject) return STATUS_OBJECT_NAME_NOT_FOUND;
    if ((options >> 24) != FILE_OPEN || (options & (FILE_DIRECTORY_FILE | FILE_DELETE_ON_CLOSE)))
        return STATUS_INVALID_PARAMETER;

    ObReferenceObject(process);
    file->FsContext = process;
    *information = FILE_OPENED;
    return STATUS_SUCCESS;
}

static NTSTATUS mouse_control(RBT_MOUSE *mouse, PIRP irp, PIO_STACK_LOCATION stack,
                              PULONG_PTR information)
{
    PFILE_OBJECT file = stack->FileObject;
    ULONG inBytes = stack->Parameters.DeviceIoControl.InputBufferLength;
    ULONG outBytes = stack->Parameters.DeviceIoControl.OutputBufferLength;
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;

    /* An inherited or duplicated handle carries no authority. */
    if (file->FsContext != PsGetCurrentProcess()) return STATUS_ACCESS_DENIED;
    /* A request can race the last handle close; it must not acquire again. */
    if (file->Flags & FO_CLEANUP_COMPLETE) return STATUS_FILE_CLOSED;

    switch (stack->Parameters.DeviceIoControl.IoControlCode) {
    case IOCTL_RBT_MOUSE_ACQUIRE:
        if (!buffer || inBytes != sizeof(ULONG_PTR) || outBytes) return STATUS_INVALID_PARAMETER;
        return mouse_acquire(mouse, file, *(const ULONG_PTR *)buffer);

    case IOCTL_RBT_MOUSE_POLL: {
        LONG motion[2];
        if (!buffer || inBytes || outBytes != sizeof(motion)) return STATUS_INVALID_PARAMETER;
        if (mouse->Owner != file) return STATUS_ACCESS_DENIED;
        NTSTATUS status = mouse_poll(mouse, motion);
        if (!NT_SUCCESS(status)) return status;
        RtlCopyMemory(buffer, motion, sizeof(motion));
        *information = sizeof(motion);
        return STATUS_SUCCESS;
    }
    case IOCTL_RBT_MOUSE_RELEASE:
        if (inBytes || outBytes) return STATUS_INVALID_PARAMETER;
        if (mouse->Owner != file) return STATUS_ACCESS_DENIED;
        return mouse_drop(mouse) ? STATUS_SUCCESS : STATUS_DEVICE_NOT_CONNECTED;

    default:
        return STATUS_INVALID_DEVICE_REQUEST;
    }
}

static NTSTATUS NTAPI mouse_dispatch(PDEVICE_OBJECT device, PIRP irp)
{
    RBT_MOUSE *mouse = device->DeviceExtension;
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(irp);
    PFILE_OBJECT file = stack->FileObject;
    PEPROCESS creator = file->FsContext, closed = NULL;
    BOOLEAN attach = stack->MajorFunction == IRP_MJ_CLEANUP && creator;
    KAPC_STATE apc;
    ULONG_PTR information = 0;
    NTSTATUS status = STATUS_SUCCESS;
    ASSERT(KeGetCurrentIrql() == PASSIVE_LEVEL);

    /* Another process may close the last handle, but only the creator's root
     * can release its capture. Attach outside the mutex, which holds off the
     * APCs that must drain before detaching. */
    if (attach) KeStackAttachProcess(&creator->Pcb, &apc);
    KeWaitForSingleObject(&mouse->Lock, Executive, KernelMode, FALSE, NULL);
    switch (stack->MajorFunction) {
    case IRP_MJ_CREATE:
        status = mouse_create(stack, &information);
        break;
    case IRP_MJ_DEVICE_CONTROL:
        status = mouse_control(mouse, irp, stack, &information);
        break;
    case IRP_MJ_CLEANUP:
        file->Flags |= FO_CLEANUP_COMPLETE;
        if (mouse->Owner == file) (VOID)mouse_drop(mouse);
        break;
    case IRP_MJ_CLOSE:
        closed = creator;
        file->FsContext = NULL;
        break;
    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }
    KeReleaseMutex(&mouse->Lock, FALSE);
    if (attach) KeUnstackDetachProcess(&apc);

    /* This may delete the process, so never under the lock. */
    if (closed) ObDereferenceObject(closed);
    return input_complete(irp, status, information);
}

static NTSTATUS NTAPI mouse_driver_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Device\\RbtMouse");
    UNICODE_STRING link = RTL_CONSTANT_STRING(L"\\DosDevices\\RbtMouse");
    PDEVICE_OBJECT device;
    UNREFERENCED_PARAMETER(registryPath);

    driver->Flags |= DRVO_LEGACY_DRIVER;
    driver->MajorFunction[IRP_MJ_CREATE] = mouse_dispatch;
    driver->MajorFunction[IRP_MJ_DEVICE_CONTROL] = mouse_dispatch;
    driver->MajorFunction[IRP_MJ_CLEANUP] = mouse_dispatch;
    driver->MajorFunction[IRP_MJ_CLOSE] = mouse_dispatch;

    NTSTATUS status = IoCreateDevice(driver, sizeof(RBT_MOUSE), &name, FILE_DEVICE_UNKNOWN,
                                     FILE_DEVICE_SECURE_OPEN, FALSE, &device);
    if (!NT_SUCCESS(status)) return status;

    /* The I/O manager zeroes the rest of the extension. */
    RBT_MOUSE *mouse = device->DeviceExtension;
    KeInitializeMutex(&mouse->Lock, 0);
    device->Flags |= DO_BUFFERED_IO;

    status = IoCreateSymbolicLink(&link, &name);
    if (!NT_SUCCESS(status)) {
        IoDeleteDevice(device);
        return status;
    }
    IopReadyDeviceObjects(driver);
    return STATUS_SUCCESS;
}

/* Optional, like the wave device. pack.py publishes the resolver only for the
 * external program's desktop. There is no service probe: whether RBT will
 * grant a capture is only known per window. */
static VOID mouse_start(VOID)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Driver\\RbtMouse");
    if (!RBT_MOUSE_RESOLVE) return;
    NTSTATUS status = IoCreateDriver(&name, mouse_driver_init);
    if (!NT_SUCCESS(status)) DbgPrint("RBT Mouse: driver creation failed: 0x%08lx\n", (ULONG)status);
}

BOOLEAN NTAPI RbtStartInput(ULONG width, ULONG height, PVOID *context)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Driver\\RbtInput");
    PDRIVER_OBJECT driver;
    ASSERT(KeGetCurrentIrql() == PASSIVE_LEVEL);

    *context = NULL;
    if (!width || !height || width > 4096 || height > 4096) return FALSE;

    NTSTATUS status = IoCreateDriver(&name, input_driver_init);
    if (NT_SUCCESS(status)) {
        status = ObReferenceObjectByName(&name, OBJ_CASE_INSENSITIVE, NULL, 0,
                                         IoDriverObjectType, KernelMode, NULL, (PVOID *)&driver);
    }
    if (!NT_SUCCESS(status)) {
        DbgPrint("RBT input: class driver creation failed: 0x%08lx\n", (ULONG)status);
        return FALSE;
    }

    RBT_INPUT *input = IoGetDriverObjectExtension(driver, driver);
    input->Width = width;
    input->Height = height;
    IopReadyDeviceObjects(driver);
    *context = input;
    ObDereferenceObject(driver);
    RbtStartWave(); /* Optional; never fails desktop startup. */
    mouse_start();  /* Likewise. */
    return TRUE;
}

static ULONG input_room(RBT_INPUT_PORT *port)
{
    /* Any accepted press reserves room for its future release, even when
     * the RIT has not drained this queue at focus-out or transport loss. */
    return port->Capacity - port->Count - port->HeldCount;
}

static BOOLEAN input_held(RBT_INPUT_PORT *port, ULONG code)
{
    return (port->Held[code / 32] & (1UL << (code % 32))) != 0;
}

static VOID input_set_held(RBT_INPUT_PORT *port, ULONG code, BOOLEAN down)
{
    ULONG bit = 1UL << (code % 32);
    if (down) {
        port->Held[code / 32] |= bit;
        ++port->HeldCount;
    } else {
        port->Held[code / 32] &= ~bit;
        --port->HeldCount;
    }
}

static USHORT input_scan(ULONG code)
{
    if (code >= 1 && code <= 83) return (USHORT)code;
    return code < RTL_NUMBER_OF(key_scan) ? key_scan[code] : 0;
}

static VOID input_key_packet(RBT_INPUT_PORT *port, USHORT scan, BOOLEAN up)
{
    KEYBOARD_INPUT_DATA packet = {.MakeCode = scan & 0xff, .Flags = up ? KEY_BREAK : KEY_MAKE};
    if ((scan >> 8) == 0xe0) packet.Flags |= KEY_E0;
    if ((scan >> 8) == 0xe1) packet.Flags |= KEY_E1;
    input_enqueue(port, &packet);
}

static BOOLEAN input_key(RBT_INPUT_PORT *port, ULONG code, ULONG value)
{
    USHORT scan = input_scan(code);
    if (!scan) return TRUE;
    if ((scan >> 8) == 0xe1) {
        /* Win32k completes the Pause make with its matching key-up. */
        if (value != 1) return TRUE;
        if (!input_room(port)) return FALSE;
    } else if (value == 2) {
        if (!input_held(port, code)) return TRUE;
        if (!input_room(port)) return FALSE;
    } else {
        BOOLEAN down = value == 1;
        if (input_held(port, code) == down) return TRUE;
        if (down && input_room(port) < 2) return FALSE;
        input_set_held(port, code, down);
    }
    input_key_packet(port, scan, value == 0);
    return TRUE;
}

static VOID input_button_packet(RBT_INPUT_PORT *port, ULONG index, BOOLEAN down)
{
    MOUSE_INPUT_DATA packet = {0};
    packet.ButtonFlags = down ? button_down[index] : button_down[index] << 1;
    input_enqueue(port, &packet);
}

static BOOLEAN input_button(RBT_INPUT_PORT *port, ULONG index, BOOLEAN down)
{
    if (input_held(port, index) == down) return TRUE;
    if (down && input_room(port) < 2) return FALSE;
    input_set_held(port, index, down);
    input_button_packet(port, index, down);
    return TRUE;
}

static VOID input_unfocus(RBT_INPUT *input)
{
    RBT_INPUT_PORT *keyboard = input->Keyboard, *pointer = input->Pointer;
    for (ULONG code = 0; keyboard->HeldCount; ++code) {
        if (input_held(keyboard, code)) {
            input_set_held(keyboard, code, FALSE);
            input_key_packet(keyboard, input_scan(code), TRUE);
        }
    }
    for (ULONG index = 0; pointer->HeldCount; ++index) {
        if (input_held(pointer, index)) {
            input_set_held(pointer, index, FALSE);
            input_button_packet(pointer, index, FALSE);
        }
    }
    input->Focused = FALSE;
}

static LONG input_absolute(ULONG value, ULONG extent)
{
    /* Win32k computes (absolute * extent) >> 16. Use the center of
     * the pixel's interval, including a nonzero (0,0): Win32k doesn't
     * recognize a class packet with both coordinates zero as movement. */
    return (LONG)(((value << 16) + 0x8000) / extent);
}

static BOOLEAN input_motion(RBT_INPUT *input, ULONG x, ULONG y)
{
    RBT_INPUT_PORT *port = input->Pointer;
    if (x >= input->Width || y >= input->Height) return FALSE;
    if (!input->Focused) return TRUE;
    if (!input_room(port)) return FALSE;

    MOUSE_INPUT_DATA packet = {
        .Flags = MOUSE_MOVE_ABSOLUTE,
        .LastX = input_absolute(x, input->Width),
        .LastY = input_absolute(y, input->Height),
    };
    input_enqueue(port, &packet);
    return TRUE;
}

#define RBT_WHEEL_PER_PACKET (MAXSHORT / RBT_WHEEL_DELTA)

static LONG input_signed_axis(ULONG bits)
{
    return (LONG)(bits ^ 0x800) - 0x800;
}

static ULONG input_wheel_packets(LONG counts)
{
    return ((ULONG)(counts < 0 ? -counts : counts) + RBT_WHEEL_PER_PACKET - 1) / RBT_WHEEL_PER_PACKET;
}

static VOID input_wheel_axis(RBT_INPUT_PORT *port, LONG counts, USHORT flags)
{
    while (counts) {
        LONG n = max(-RBT_WHEEL_PER_PACKET, min(RBT_WHEEL_PER_PACKET, counts));
        MOUSE_INPUT_DATA packet = {0};
        packet.ButtonFlags = flags;
        packet.ButtonData = (USHORT)(SHORT)(n * RBT_WHEEL_DELTA);
        input_enqueue(port, &packet);
        counts -= n;
    }
}

static BOOLEAN input_wheel(RBT_INPUT_PORT *port, ULONG scalar)
{
    LONG vertical = input_signed_axis(scalar & 0xfff);
    LONG horizontal = input_signed_axis((scalar >> 12) & 0xfff);
    if (input_room(port) < input_wheel_packets(vertical) + input_wheel_packets(horizontal)) return FALSE;
    input_wheel_axis(port, vertical, MOUSE_WHEEL);
    input_wheel_axis(port, horizontal, MOUSE_HWHEEL);
    return TRUE;
}

static BOOLEAN input_event(RBT_INPUT *input, ULONG scalar)
{
    ULONG value = (scalar >> 16) & 3, code = scalar & 0xffff;
    switch (scalar >> 24) {
    case 1:  /* evdev key: release, make, repeat */
        if ((scalar & 0x00fc0000) || !code || value > 2) return FALSE;
        return !input->Focused || input_key(input->Keyboard, code, value);
    case 2:
        return input_motion(input, scalar & 0xfff, (scalar >> 12) & 0xfff);
    case 3:  /* evdev BTN_LEFT through BTN_EXTRA */
        if ((scalar & 0x00fc0000) || value > 1 || code < 0x110 ||
            code - 0x110 >= RTL_NUMBER_OF(button_down)) return FALSE;
        return !input->Focused || input_button(input->Pointer, code - 0x110, value == 1);
    case 4:
        return !input->Focused || input_wheel(input->Pointer, scalar);
    case 5:
        if (scalar == 0x05000001) input->Focused = TRUE;
        else if (scalar == 0x05000000) input_unfocus(input);
        else return FALSE;
        return TRUE;
    default: /* Close belongs to the owner; a lost stream arrives as -1. */
        return FALSE;
    }
}

static PIRP input_service(RBT_INPUT_PORT *port, PULONG bytes)
{
    PIRP irp = port->Count ? input_take_read(port) : NULL;
    if (irp) *bytes = input_dequeue(port, irp, IoGetCurrentIrpStackLocation(irp)->Parameters.Read.Length);
    return irp;
}

BOOLEAN NTAPI RbtInput(PVOID context, ULONG scalar)
{
    RBT_INPUT *input = context;
    ULONG keyBytes, pointerBytes;
    KIRQL irql;
    /* Nothing here waits or touches pageable memory. The packets are in the
     * driver object extension, and the ports in device extensions; those, the
     * IRPs and their system buffers are all nonpaged. The cancel spin lock and
     * IoCompleteRequest both allow DISPATCH_LEVEL. */
    ASSERT(KeGetCurrentIrql() <= DISPATCH_LEVEL);
    if (!scalar) return TRUE;

    IoAcquireCancelSpinLock(&irql);
    BOOLEAN accepted = input_event(input, scalar);
    if (!accepted) input_unfocus(input);
    PIRP keyboard = input_service(input->Keyboard, &keyBytes);
    PIRP pointer = input_service(input->Pointer, &pointerBytes);
    IoReleaseCancelSpinLock(irql);

    /* The I/O manager copies the buffered class data and queues the read
     * APC on the original RIT thread. Never call Win32k on the producer. */
    if (keyboard) input_complete(keyboard, STATUS_SUCCESS, keyBytes);
    if (pointer) input_complete(pointer, STATUS_SUCCESS, pointerBytes);
    return accepted;
}
