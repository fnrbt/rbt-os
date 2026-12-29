/* Desktop TCP for a client in a separate root, app syscall 0x71000003.
 * Included after admit(). The host reads the operation from the registers of
 * the stopped caller which the ticket names, and the kernel captures from or
 * writes to its memory. Nothing is copied here, only checked. */
#define TCP_EXEC      0x72ULL
#define TCP_ENDPOINT  6    /* IPv4 address, then port, both in network order. */
#define TCP_SEGMENT   1460
#define TCP_EFAULT    (-10014LL) /* -WSAEFAULT */
#define TCP_EINVAL    (-10022LL) /* -WSAEINVAL */

enum { TCP_CONNECT = 1, TCP_SEND, TCP_RECV, TCP_POLL, TCP_CLOSE };

/* The arguments must be the stopped caller's own, unmodified: the host acts on
 * its registers, so checking any other values would prove nothing. */
static LONG64 desktop_tcp(GUEST *guest, ULONG64 op, ULONG64 va, ULONG64 len, ULONG64 token, ULONG64 ticket)
{
    if (guest->Thread != PsGetCurrentThread()) __builtin_trap();
    if (op == TCP_CONNECT ? token != 0 : (LONG64)token <= 0) return TCP_EINVAL;
    switch (op) {
    case TCP_CONNECT:
        if (len != TCP_ENDPOINT) return TCP_EINVAL;
        break;
    case TCP_SEND:
    case TCP_RECV:
        if (!len || len > TCP_SEGMENT) return TCP_EINVAL;
        break;
    case TCP_POLL:
    case TCP_CLOSE:
        if (va || len) return TCP_EINVAL;
        break;
    default:
        return TCP_EINVAL;
    }
    if (len && !admit(guest, va, len, op == TCP_RECV)) return TCP_EFAULT;

    LONG64 result;
    __asm__ volatile("syscall" : "=a"(result) : "0"(TCP_EXEC), "D"(ticket)
                     : "rcx", "r11", "memory", "cc");
    return result;
}
