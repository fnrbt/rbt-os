/* Win64 entry and direct Windows syscall for the split executive's probe. */
    .text

/* No parameters are used, and only a mapped stack is assumed. */
    .globl ProbeStart
ProbeStart:
    and $-16, %rsp
    sub $32, %rsp
    call ProbeMain
    ud2

/* NTSTATUS RbtDirect(a1, a2, a3, a4, a5, service)
 * The Win64 frame of this call is the service frame: RDX, R8 and R9 are in
 * place and a5 is at 40(%rsp), above the return address and home space. */
    .globl RbtDirect
RbtDirect:
    mov 48(%rsp), %eax
    mov %rcx, %r10
    syscall
    ret
