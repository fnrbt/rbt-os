#include <ntoskrnl.h>

VOID KiSetupUserCalloutFrame(PUCALLOUT_FRAME, PKTRAP_FRAME, ULONG, PVOID, ULONG);
C_ASSERT(sizeof(UCALLOUT_FRAME) == 0x58);

int CallbackSender(unsigned argument)
{
    KTRAP_FRAME trap = {0};
    UCALLOUT_FRAME frame;
    volatile ULONG *wire = (volatile ULONG *)0x8000030000ULL;
    if (argument != 1 && argument != 2) return 211;
    trap.Rip = (ULONG_PTR)__builtin_return_address(0);
    __asm__ volatile("mov %%rsp,%0" : "=r"(trap.Rsp));
    KiSetupUserCalloutFrame(&frame, &trap, argument == 1 ? 12 : 1, NULL, 0);
    if (frame.MachineFrame.Rip != trap.Rip || frame.MachineFrame.Rsp != trap.Rsp ||
        frame.Buffer != &frame + 1 || frame.Length) return 212;
    wire[0] = frame.ApiNumber;
    wire[1] = frame.Length;
    wire[2] = (ULONG)((PUCHAR)frame.Buffer - (PUCHAR)&frame);
    register ULONG_PTR offset __asm__("r10") = 0;
    ULONG_PTR rc = 0x1006d;
    __asm__ volatile("syscall" : "+a"(rc), "+r"(offset) : "d"((ULONG_PTR)12) : "rcx", "r11", "memory");
    if (rc || wire[1]) return 213;
    return (NTSTATUS)wire[0] == (argument == 1 ? STATUS_SUCCESS : STATUS_INFO_LENGTH_MISMATCH) ? 0 : 214;
}
