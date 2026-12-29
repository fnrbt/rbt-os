// Replaces ../../resources/transport.S with a call to EndpointCall, which gets the same arguments.
// Checks the stack alignment that F# leaves, and afterwards clobbers every volatile register.
    .text
    .globl RbtResourceCall
    .def RbtResourceCall; .scl 2; .type 32; .endef
    .p2align 4
RbtResourceCall:
    lea 8(%rsp), %rax
    test $15, %al
    jz 1f
    xor %ecx, %ecx              // EndpointCall reports service 0.
1:  sub $40, %rsp
    call *__imp_EndpointCall(%rip)
    add $40, %rsp
    mov $-1, %rcx
    .irp r, rdx, r8, r9, r10, r11
    mov %rcx, %\r
    .endr
    .irp n, 0, 1, 2, 3, 4, 5
    pcmpeqd %xmm\n, %xmm\n
    .endr
    // The caller's shadow space is ours too.
    .irp at, 8, 16, 24, 32
    mov %rcx, \at(%rsp)
    .endr
    ret
