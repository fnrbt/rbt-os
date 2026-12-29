#include <ntoskrnl.h>
#include "wave.h"

#define RBT_WAVE_PROBE 0x33000000u
#define RBT_WAVE_SUBMIT 0x33010000u
#define RBT_WAVE_POLL 0x33020000u
#define RBT_WAVE_CLOCK 0x39000002u
#define RBT_WAVE_FRAME 4u
#define RBT_WAVE_MAX_BYTES 4096u
#define RBT_WAVE_QUEUE 4u
/* Attribution evidence: PCM excerpts that a recording can be searched for. */
#define RBT_WAVE_EXCERPT 32u       /* Frames. The line must fit DbgPrint's 512 bytes. */
#define RBT_WAVE_AUDIBLE 256       /* An excerpt has at least one sample this far from zero... */
#define RBT_WAVE_CLIP 0x7f00       /* ...and none from here up, which QEMU's mixer may saturate. */
#define RBT_WAVE_CLAIM_EVIDENCE 4u /* Excerpts per claim, */
#define RBT_WAVE_EVIDENCE_GAP 48u  /* at least this many submissions apart (about a second), */
#define RBT_WAVE_EVIDENCE 256u     /* and per boot. */
/* Private to this driver; programs only ever see the I/O manager's copy. */
#define RBT_WAVE_GRANT ((PUCHAR)(ULONG_PTR)0x8000036000ULL)

extern LONG64 RbtCall(ULONG);
extern BOOLEAN RbtExternalProcess(PEPROCESS process);

/* An accepted submission. It keeps its submitter's identity, because a later
 * claim by another process may be what retires it. */
typedef struct {
    ULONG Bytes, Claim, Pid, Sequence;
    BOOLEAN Evidence; /* Its excerpt was printed, so print its completion. */
} RBT_WAVE_PENDING;

/* Lock covers everything here, the exchange page and the wire. Each open
 * file holds a reference to its creating process in FsContext until close. */
typedef struct {
    KMUTEX Lock;
    PFILE_OBJECT Owner;
    /* FIFO of submissions not yet completed; can outlive Owner. */
    RBT_WAVE_PENDING Pending[RBT_WAVE_QUEUE];
    ULONG Head, Count;
    ULONG Claim, Sequence; /* Claims so far, and submissions in the current one. */
    ULONG ClaimEvidence, NextEvidence, Evidence;
    BOOLEAN Faulted; /* Bad completion seen; the current claim is dead. */
    BOOLEAN Submitted, Completed; /* First-event messages already printed. */
} RBT_WAVE;

static NTSTATUS wave_create(PIO_STACK_LOCATION stack, PULONG_PTR information)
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

/* Any nonzero answer, including an error, retires exactly the oldest
 * submission. An answer that doesn't match it faults the current claim. */
static NTSTATUS wave_poll(RBT_WAVE *wave, PULONG bytes)
{
    *bytes = 0;
    if (!wave->Count) return STATUS_SUCCESS;
    LONG64 result = RbtCall(RBT_WAVE_POLL);
    if (!result) return STATUS_SUCCESS;

    const RBT_WAVE_PENDING *oldest = &wave->Pending[wave->Head]; /* Not reused under this lock. */
    ULONG submitted = oldest->Bytes;
    wave->Head = (wave->Head + 1) % RBT_WAVE_QUEUE;
    wave->Count--;
    if (result != (LONG64)submitted) {
        wave->Faulted = TRUE;
        return STATUS_IO_DEVICE_ERROR;
    }
    if (!wave->Completed) {
        wave->Completed = TRUE;
        DbgPrint("RBT Wave: first complete bytes=%lu ms=%lu\n", submitted, (ULONG)RbtCall(RBT_WAVE_CLOCK));
    }
    if (oldest->Evidence)
        DbgPrint("RBT Wave: complete claim=%lu pid=%lu seq=%lu bytes=%lu\n",
                 oldest->Claim, oldest->Pid, oldest->Sequence, submitted);
    *bytes = submitted;
    return STATUS_SUCCESS;
}

static NTSTATUS wave_claim(RBT_WAVE *wave, PFILE_OBJECT file)
{
    ULONG discarded;
    if (wave->Owner == file) return wave->Faulted ? STATUS_IO_DEVICE_ERROR : STATUS_SUCCESS;
    if (wave->Owner) {
        /* A handle duplicated elsewhere delays cleanup past its creator's
         * exit. Nobody can use that claim any more, so don't honor it. */
        PEPROCESS process = wave->Owner->FsContext;
        if (!PspIsProcessExiting(process)) return STATUS_SHARING_VIOLATION;
        wave->Owner = NULL;
    }
    /* Retire all of the last owner's submissions, good or bad, before
     * admitting a new one. The caller retries if any is still playing. */
    while (wave->Count) {
        ULONG before = wave->Count;
        (VOID)wave_poll(wave, &discarded);
        if (wave->Count == before) return STATUS_DEVICE_BUSY;
    }
    wave->Faulted = FALSE;
    wave->Owner = file;
    wave->Claim++;
    wave->Sequence = wave->ClaimEvidence = wave->NextEvidence = 0;
    return STATUS_SUCCESS;
}

/* Find RBT_WAVE_EXCERPT frames that are audible and change at least twice, so that
 * silence, constant levels and single steps never count. Frames may repeat, as in
 * square waves and resampled sound. Returns NULL if there are none. Keep the rule
 * in step with valid_excerpt() in scripts/crysis.py. */
static const SHORT *wave_excerpt(const SHORT *pcm, ULONG frames)
{
    ULONG start = 0;                /* The frame after the last clipped one. */
    ULONG previous = 0, latest = 0; /* The last two frames that differ from the one before. */
    ULONG audible = 0;              /* The frame after the last audible one. */
    for (ULONG i = 0; i < frames; ++i) {
        LONG left = pcm[2 * i], right = pcm[2 * i + 1];
        if (left >= RBT_WAVE_CLIP || right >= RBT_WAVE_CLIP) {
            start = i + 1;
            continue;
        }
        if (i > start && (left != pcm[2 * i - 2] || right != pcm[2 * i - 1])) {
            previous = latest;
            latest = i;
        }
        if (left >= RBT_WAVE_AUDIBLE || left <= -RBT_WAVE_AUDIBLE ||
            right >= RBT_WAVE_AUDIBLE || right <= -RBT_WAVE_AUDIBLE) audible = i + 1;
        if (i + 1 - start < RBT_WAVE_EXCERPT) continue;
        /* A change at the first frame itself is not visible inside the excerpt. */
        ULONG first = i + 1 - RBT_WAVE_EXCERPT;
        if (previous > first && audible > first) return pcm + 2 * first;
    }
    return NULL;
}

/* Print an excerpt of an accepted submission, if one is due and it has any. */
static VOID wave_evidence(RBT_WAVE *wave, RBT_WAVE_PENDING *pending, const VOID *buffer)
{
    static const CHAR digits[] = "0123456789abcdef";
    CHAR hex[2 * RBT_WAVE_EXCERPT * RBT_WAVE_FRAME + 1];
    if (wave->Evidence == RBT_WAVE_EVIDENCE || wave->ClaimEvidence == RBT_WAVE_CLAIM_EVIDENCE ||
        pending->Sequence < wave->NextEvidence) return;
    const UCHAR *excerpt = (const UCHAR *)wave_excerpt(buffer, pending->Bytes / RBT_WAVE_FRAME);
    if (!excerpt) return;

    for (ULONG i = 0; i < RBT_WAVE_EXCERPT * RBT_WAVE_FRAME; ++i) {
        hex[2 * i] = digits[excerpt[i] >> 4];
        hex[2 * i + 1] = digits[excerpt[i] & 15];
    }
    hex[sizeof(hex) - 1] = 0;
    pending->Evidence = TRUE;
    wave->Evidence++;
    wave->ClaimEvidence++;
    wave->NextEvidence = pending->Sequence + RBT_WAVE_EVIDENCE_GAP;
    DbgPrint("RBT Wave: submit claim=%lu pid=%lu seq=%lu bytes=%lu pcm=%s\n",
             pending->Claim, pending->Pid, pending->Sequence, pending->Bytes, hex);
}

static NTSTATUS wave_submit(RBT_WAVE *wave, const VOID *buffer, ULONG bytes)
{
    if (wave->Faulted) return STATUS_IO_DEVICE_ERROR;
    if (wave->Count == RBT_WAVE_QUEUE) return STATUS_DEVICE_BUSY;
    /* The host copies the page before SUBMIT returns, so it can be reused
     * while earlier submissions are still playing. */
    RtlCopyMemory(RBT_WAVE_GRANT, buffer, bytes);
    if (RbtCall(RBT_WAVE_SUBMIT | bytes) != 1) return STATUS_IO_DEVICE_ERROR;
    /* wave_control admits only the owner's creating process here. */
    RBT_WAVE_PENDING *pending = &wave->Pending[(wave->Head + wave->Count) % RBT_WAVE_QUEUE];
    pending->Bytes = bytes;
    pending->Claim = wave->Claim;
    pending->Pid = HandleToUlong(PsGetCurrentProcessId());
    pending->Sequence = ++wave->Sequence;
    pending->Evidence = FALSE;
    wave->Count++;
    if (!wave->Submitted) {
        wave->Submitted = TRUE;
        DbgPrint("RBT Wave: first submit bytes=%lu ms=%lu\n", bytes, (ULONG)RbtCall(RBT_WAVE_CLOCK));
    }
    wave_evidence(wave, pending, buffer);
    return STATUS_SUCCESS;
}

static NTSTATUS wave_control(RBT_WAVE *wave, PIRP irp, PIO_STACK_LOCATION stack,
                             PULONG_PTR information)
{
    PFILE_OBJECT file = stack->FileObject;
    ULONG inBytes = stack->Parameters.DeviceIoControl.InputBufferLength;
    ULONG outBytes = stack->Parameters.DeviceIoControl.OutputBufferLength;
    PVOID buffer = irp->AssociatedIrp.SystemBuffer;

    /* An inherited or duplicated handle carries no authority. */
    if (file->FsContext != PsGetCurrentProcess()) return STATUS_ACCESS_DENIED;
    /* A request can race the last handle close; it must not claim again. */
    if (file->Flags & FO_CLEANUP_COMPLETE) return STATUS_FILE_CLOSED;

    switch (stack->Parameters.DeviceIoControl.IoControlCode) {
    case IOCTL_RBT_WAVE_PROBE:
        if (inBytes || outBytes) return STATUS_INVALID_PARAMETER;
        return RbtCall(RBT_WAVE_PROBE) == 1 ? STATUS_SUCCESS : STATUS_DEVICE_NOT_READY;

    case IOCTL_RBT_WAVE_CLAIM:
        if (inBytes || outBytes) return STATUS_INVALID_PARAMETER;
        return wave_claim(wave, file);

    case IOCTL_RBT_WAVE_SUBMIT:
        if (wave->Owner != file) return STATUS_ACCESS_DENIED;
        if (!buffer || outBytes || inBytes < RBT_WAVE_FRAME || inBytes > RBT_WAVE_MAX_BYTES ||
            (inBytes & (RBT_WAVE_FRAME - 1))) return STATUS_INVALID_PARAMETER;
        return wave_submit(wave, buffer, inBytes);

    case IOCTL_RBT_WAVE_POLL: {
        ULONG bytes;
        if (wave->Owner != file) return STATUS_ACCESS_DENIED;
        if (!buffer || inBytes || outBytes != sizeof(bytes)) return STATUS_INVALID_PARAMETER;
        if (wave->Faulted) return STATUS_IO_DEVICE_ERROR;
        NTSTATUS status = wave_poll(wave, &bytes);
        if (!NT_SUCCESS(status)) return status;
        *(PULONG)buffer = bytes;
        *information = sizeof(bytes);
        return STATUS_SUCCESS;
    }
    default:
        return STATUS_INVALID_DEVICE_REQUEST;
    }
}

static NTSTATUS NTAPI wave_dispatch(PDEVICE_OBJECT device, PIRP irp)
{
    RBT_WAVE *wave = device->DeviceExtension;
    PIO_STACK_LOCATION stack = IoGetCurrentIrpStackLocation(irp);
    PFILE_OBJECT file = stack->FileObject;
    PEPROCESS closed = NULL;
    ULONG_PTR information = 0;
    NTSTATUS status = STATUS_SUCCESS;
    ASSERT(KeGetCurrentIrql() == PASSIVE_LEVEL);

    KeWaitForSingleObject(&wave->Lock, Executive, KernelMode, FALSE, NULL);
    switch (stack->MajorFunction) {
    case IRP_MJ_CREATE:
        status = wave_create(stack, &information);
        break;
    case IRP_MJ_DEVICE_CONTROL:
        status = wave_control(wave, irp, stack, &information);
        break;
    case IRP_MJ_CLEANUP:
        /* The queue stays tracked, so the next claim discards its completions. */
        file->Flags |= FO_CLEANUP_COMPLETE;
        if (wave->Owner == file) wave->Owner = NULL;
        break;
    case IRP_MJ_CLOSE:
        closed = file->FsContext;
        file->FsContext = NULL;
        break;
    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }
    KeReleaseMutex(&wave->Lock, FALSE);

    /* This may delete the process, so never under the lock. */
    if (closed) ObDereferenceObject(closed);
    irp->IoStatus.Status = status;
    irp->IoStatus.Information = information;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

static NTSTATUS NTAPI wave_driver_init(PDRIVER_OBJECT driver, PUNICODE_STRING registryPath)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Device\\RbtWave");
    UNICODE_STRING link = RTL_CONSTANT_STRING(L"\\DosDevices\\RbtWave");
    PDEVICE_OBJECT device;
    UNREFERENCED_PARAMETER(registryPath);

    driver->Flags |= DRVO_LEGACY_DRIVER;
    driver->MajorFunction[IRP_MJ_CREATE] = wave_dispatch;
    driver->MajorFunction[IRP_MJ_DEVICE_CONTROL] = wave_dispatch;
    driver->MajorFunction[IRP_MJ_CLEANUP] = wave_dispatch;
    driver->MajorFunction[IRP_MJ_CLOSE] = wave_dispatch;

    NTSTATUS status = IoCreateDevice(driver, sizeof(RBT_WAVE), &name, FILE_DEVICE_UNKNOWN,
                                     FILE_DEVICE_SECURE_OPEN, FALSE, &device);
    if (!NT_SUCCESS(status)) return status;

    /* The I/O manager zeroes the rest of the extension. */
    RBT_WAVE *wave = device->DeviceExtension;
    KeInitializeMutex(&wave->Lock, 0);
    device->Flags |= DO_BUFFERED_IO;

    status = IoCreateSymbolicLink(&link, &name);
    if (!NT_SUCCESS(status)) {
        IoDeleteDevice(device);
        return status;
    }
    IopReadyDeviceObjects(driver);
    return STATUS_SUCCESS;
}

VOID NTAPI RbtStartWave(VOID)
{
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Driver\\RbtWave");
    ASSERT(KeGetCurrentIrql() == PASSIVE_LEVEL);

    if (RbtCall(RBT_WAVE_PROBE) != 1) return;
    NTSTATUS status = IoCreateDriver(&name, wave_driver_init);
    if (!NT_SUCCESS(status)) DbgPrint("RBT Wave: driver creation failed: 0x%08lx\n", (ULONG)status);
}
