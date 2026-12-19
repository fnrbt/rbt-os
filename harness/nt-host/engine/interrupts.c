#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>

extern LONG64 RbtCall(ULONG);

/* INT 2D is not an RBT interrupt gate. Emit only bounded print records
 * through this instance's diagnostic channel, never a client pointer. */
NTSTATUS NTAPI RbtDebugService(ULONG service, PUCHAR bytes, ULONG count, PVOID arg1, PVOID arg2)
{
    if (service != 1) return STATUS_NOT_SUPPORTED;
    if (count > 512) return STATUS_INVALID_BUFFER_SIZE;
    if (RbtCall(0x3a000000 | count)) return STATUS_DEVICE_NOT_READY;
    while (count) {
        ULONG word = 0x3b000000;
        for (ULONG i = 0; i < 3 && count; ++i, --count) word |= (ULONG)*bytes++ << (i * 8);
        if (RbtCall(word)) return STATUS_DEVICE_NOT_READY;
    }
    return STATUS_SUCCESS;
}

extern VOID NTAPI KiDpcInterruptHandler(VOID);
extern VOID NTAPI KiDeliverApc(KPROCESSOR_MODE, PKEXCEPTION_FRAME, PKTRAP_FRAME);

/* Per-processor IRR, coalesced like the two APIC self-interrupt vectors.
 * Acknowledgement precedes dispatch: the handler can switch NT threads. */
static VOID drain(VOID)
{
    while (!__readgsbyte(0xc0)) {
        UCHAR pending = __readgsbyte(0xc1);
        KIRQL old = KeGetCurrentIrql();
        KIRQL level = (pending & (1 << DISPATCH_LEVEL)) ? DISPATCH_LEVEL : APC_LEVEL;
        if (!pending || level <= old) break;
        __writegsbyte(0xc1, pending & ~(1 << level));
        if (level == DISPATCH_LEVEL) {
            _disable();
            KiDpcInterruptHandler();
            __writegsbyte(0xc0, 0);
        } else {
            __writegsbyte(0x50, APC_LEVEL);
            KiDeliverApc(KernelMode, NULL, NULL);
            __writegsbyte(0x50, old);
        }
    }
}

VOID NTAPI RbtInterrupts(PKIPCR pcr)
{
    C_ASSERT(FIELD_OFFSET(KIPCR, HalReserved[2]) == 0xc8);
    RtlCopyMemory(&pcr->HalReserved[2], &(PVOID){(PVOID)drain}, sizeof(PVOID));
}

VOID FASTCALL RbtRequestInterrupt(KIRQL level)
{
    if (level != DISPATCH_LEVEL && level != APC_LEVEL) __builtin_trap();
    __writegsbyte(0xc1, __readgsbyte(0xc1) | (1 << level));
    drain();
}

VOID FASTCALL RbtClearInterrupt(KIRQL level)
{
    if (level != DISPATCH_LEVEL && level != APC_LEVEL) __builtin_trap();
    __writegsbyte(0xc1, __readgsbyte(0xc1) & ~(1 << level));
}
