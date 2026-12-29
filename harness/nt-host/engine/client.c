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

/* An isolated profile binds NTDLL to its SPSC thunk, which has no ring until
 * a child runs. These engine-only entries stand in for the bound veneers:
 * EAX=service number, call frame intact, then the same local dispatcher. */
#define ISOLATED_ENTRY 0x80017ff000ULL
extern VOID KiSystemCallEntry64(VOID);
extern __typeof__(NtCreateEvent) RbtClientCreate;
extern __typeof__(NtWaitForSingleObject) RbtClientWait;
extern __typeof__(NtClose) RbtClientClose;
static ULONG RbtClientServices[3] __attribute__((used));
__asm__(".text\n"
        "RbtClientCreate:\n"
        "mov RbtClientServices(%rip), %eax\n"
        "jmp KiSystemCallEntry64\n"
        "RbtClientWait:\n"
        "mov RbtClientServices+4(%rip), %eax\n"
        "jmp KiSystemCallEntry64\n"
        "RbtClientClose:\n"
        "mov RbtClientServices+8(%rip), %eax\n"
        "jmp KiSystemCallEntry64\n");

/* Decode the packer's mov eax, service; jmp rel32; int3. */
static ULONG64 veneer_target(PVOID export, PULONG service)
{
    PUCHAR code = export;
    if (code[0] != 0xb8 || code[5] != 0xe9 || code[10] != 0xcc) return 0;
    *service = *(UNALIGNED ULONG *)(code + 1);
    return (ULONG64)(code + 10) + *(UNALIGNED LONG *)(code + 6);
}

/* A desktop split's trusted roots have two jumps into this executive here, not
 * the ring code, so the bound veneers themselves can be exercised. */
extern NTSTATUS NTAPI RbtDebugService(ULONG, PUCHAR, ULONG, PVOID, PVOID);
static BOOLEAN trusted_jump(ULONG offset, ULONG64 target)
{
    PUCHAR code = (PUCHAR)ISOLATED_ENTRY + offset;
    return code[0] == 0xe9 && (ULONG64)(code + 5) + *(UNALIGNED LONG *)(code + 1) == target;
}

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
    ULONG64 target = veneer_target(create, &RbtClientServices[0]);
    if (veneer_target(wait, &RbtClientServices[1]) != target ||
        veneer_target(close, &RbtClientServices[2]) != target) return FALSE;
    if (target == ISOLATED_ENTRY) {
        if (PsGetCurrentProcess() != PsInitialSystemProcess) return FALSE;
        if (*(PUCHAR)ISOLATED_ENTRY == 0xe9) {
            /* Call through the veneers and trampoline, but only if it is ours. */
            if (!trusted_jump(0, (ULONG64)KiSystemCallEntry64) ||
                !trusted_jump(32, (ULONG64)RbtDebugService)) return FALSE;
        } else {
            create = RbtClientCreate;
            wait = RbtClientWait;
            close = RbtClientClose;
        }
    } else if (target != (ULONG64)KiSystemCallEntry64) return FALSE;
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
