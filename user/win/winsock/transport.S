// int64_t WINAPI RbtTcpCall(int64_t op, void *buffer, int64_t length, int64_t token)
//
// Legacy synchronous fallback syscall in rbttcp.dll, in an object of its own so that tests can
// replace it. SYSCALL overwrites rcx, so op travels in r10; buffer, length and token are already
// in rdx, r8 and r9. It also overwrites r11, which is volatile here. The result is >= 0 or a
// negated WSA error.
    .text
    .globl RbtTcpCall
    .def RbtTcpCall; .scl 2; .type 32; .endef
    .p2align 4
RbtTcpCall:
    movq %rcx, %r10
    movl $0x71000003, %eax
    syscall
    retq

// int64_t WINAPI RbtTcpDoorbell(int64_t op, int64_t arg1, int64_t arg2)
//
// Doorbell-only wakeup over RingLink (0x10B0) for zero-copy SPSC rbt_ring socket transfers:
// avoids synchronous 0x72 tcpCall + Pager staging bounces.
    .globl RbtTcpDoorbell
    .def RbtTcpDoorbell; .scl 2; .type 32; .endef
    .p2align 4
RbtTcpDoorbell:
    movq %rcx, %r10
    movl $0x10B0, %eax
    syscall
    retq
