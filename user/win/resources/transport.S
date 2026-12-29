// int64_t WINAPI RbtResourceCall(int64_t service, int64_t op, void *buffer, int64_t length)
//
// The only system call for launch resources, and in an object of its own so that tests can replace
// it. SYSCALL overwrites rcx, so service travels in r10; op, buffer and length are already in rdx,
// r8 and r9. It also overwrites r11, which is volatile here. See NtResources.fs for the results.
    .text
    .globl RbtResourceCall
    .def RbtResourceCall; .scl 2; .type 32; .endef
    .p2align 4
RbtResourceCall:
    movq %rcx, %r10
    movl $0x71000004, %eax
    syscall
    retq
