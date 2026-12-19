#include <ntoskrnl.h>
#define NDEBUG
#include <debug.h>

VOID RbtBindTls(PVOID base)
{
    LONG64 result;
    __asm__ volatile("syscall" : "=a"(result) : "0"(0x6fULL), "D"(base)
                     : "rcx", "r11", "memory", "cc");
    if (result) __builtin_trap();
}

/* Keep the live System stack above the service entry point, as a nested
 * callback does. This only tests the machine ABI, not Ps user creation. */
BOOLEAN NTAPI RbtRunClient(PVOID top, PULONG64 rspBase, BOOLEAN (NTAPI *run)(VOID));
__asm__(".text\n"
        "RbtRunClient:\n"
        "push %rbx\n"
        "mov %rsp, %rbx\n"
        "mov %rsp, (%rdx)\n"
        "lea -32(%rcx), %rsp\n"
        "call *%r8\n"
        "mov %rbx, %rsp\n"
        "pop %rbx\n"
        "ret\n");

static BOOLEAN NTAPI exercise(VOID)
{
    PVOID dll = (PVOID)0x8001400000ULL;
    __typeof__(&NtCreateEvent) create = RtlFindExportedRoutineByName(dll, "NtCreateEvent");
    __typeof__(&NtWaitForSingleObject) wait = RtlFindExportedRoutineByName(dll, "NtWaitForSingleObject");
    __typeof__(&NtClose) close = RtlFindExportedRoutineByName(dll, "NtClose");
    LARGE_INTEGER poll = {0};
    HANDLE event;
    PVOID self;
    __asm__ volatile("movq %%gs:0, %0" : "=r"(self));
    if (!create || !wait || !close || self != dll) return FALSE;
    if (create(&event, EVENT_ALL_ACCESS, NULL, SynchronizationEvent, TRUE) != STATUS_SUCCESS ||
        KeGetPreviousMode() != UserMode) return FALSE;
    return wait(event, FALSE, &poll) == STATUS_SUCCESS && wait(event, FALSE, &poll) == STATUS_TIMEOUT &&
           close(event) == STATUS_SUCCESS;
}

BOOLEAN NTAPI RbtProveClient(VOID)
{
    PKPRCB cpu = KeGetCurrentPrcb();
    PKTHREAD thread = KeGetCurrentThread();
    PKTRAP_FRAME frame = thread->TrapFrame;
    ULONG64 saved = cpu->RspBase;
    ULONG count = cpu->KeSystemCalls;
    PVOID memory = ExAllocatePoolWithTag(NonPagedPool, 4 * PAGE_SIZE, 'clbR');
    if (!memory) return FALSE;
    *(PVOID *)memory = (PVOID)0x8001400000ULL;
    RbtBindTls(memory);
    BOOLEAN ok = RbtRunClient((PUCHAR)memory + 4 * PAGE_SIZE, &cpu->RspBase, exercise);
    cpu->RspBase = saved;
    thread->PreviousMode = KernelMode;
    RbtBindTls(KeGetPcr());
    ExFreePoolWithTag(memory, 'clbR');
    return ok && frame == thread->TrapFrame && cpu->KeSystemCalls == count + 4;
}
