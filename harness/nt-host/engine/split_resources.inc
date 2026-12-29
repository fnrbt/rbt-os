/* Launch resources for a client in a separate root, app syscall 0x71000004.
 * Included after desktop_socket(). As for TCP, the host reads the request from
 * the registers of the stopped caller which the ticket names. Nothing is copied
 * here, only checked. The reply is a signed 64-bit value, not an NTSTATUS. */
#define RESOURCE_EXEC   0x73ULL
#define RESOURCE_MOST   4096
#define RESOURCE_DENIED (-1LL)

enum { RESOURCE_FIRST = 1, RESOURCE_LAST = 5 };

/* The buffer is both input and output. An empty one is never looked at. */
static ULONG64 NTAPI desktop_resources(ULONG64 service, ULONG64 op, ULONG64 va, ULONG64 length)
{
    GUEST *guest = desktop_guest();
    UNREFERENCED_PARAMETER(op);
    if (!guest || guest->Thread != PsGetCurrentThread()) __builtin_trap();
    if (service < RESOURCE_FIRST || service > RESOURCE_LAST || length > RESOURCE_MOST ||
        (length && !admit(guest, va, length, TRUE))) return (ULONG64)RESOURCE_DENIED;

    LONG64 result;
    __asm__ volatile("syscall" : "=a"(result) : "0"(RESOURCE_EXEC), "D"(guest->Ticket)
                     : "rcx", "r11", "memory", "cc");
    return (ULONG64)result;
}
