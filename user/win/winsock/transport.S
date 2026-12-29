// int64_t WINAPI RbtTcpCall(int64_t op, void *buffer, int64_t length, int64_t token)
//
// The only system call in rbttcp.dll, and in an object of its own so that tests can replace it.
// SYSCALL overwrites rcx, so op travels in r10; buffer, length and token are already in rdx, r8
// and r9. It also overwrites r11, which is volatile here. The result is >= 0 or a negated WSA error.
    .text
    .globl RbtTcpCall
    .def RbtTcpCall; .scl 2; .type 32; .endef
    .p2align 4
RbtTcpCall:
    movq %rcx, %r10
    movl $0x71000003, %eax
    syscall
    retq
