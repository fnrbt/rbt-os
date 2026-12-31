// int64_t WINAPI RbtResourceCall(int64_t service, int64_t op, void *buffer, int64_t length)
//
// Zero-syscall rbt_ring SPSC transport for launch resources (LaneResources =
// lane 7 at 0x803e180000). Enqueues TagNtResourceReq (0x52530001) directly into
// the 35-page ring and dequeues TagNtResourceResp (0x52530002): 0 syscalls while
// the service is active; ONE single `syscall` instruction (0x10B0 doorbell/wait)
// invoked ONLY when peer's waiting mask is nonzero or when parking.
//
// Exports ONLY the single global symbol `RbtResourceCall` so test link audits
// remain invariant. Define RBT_LEGACY_RESOURCE_TRAP for the cold 0x71000004 stub.
    .text
    .globl RbtResourceCall
    .def RbtResourceCall; .scl 2; .type 32; .endef
    .p2align 4
RbtResourceCall:
#ifdef RBT_LEGACY_RESOURCE_TRAP
    movq %rcx, %r10
    movl $0x71000004, %eax
    syscall
    retq
#else
    pushq %rbx
    pushq %rdi
    pushq %rsi
    pushq %r12
    pushq %r13
    pushq %r14
    pushq %r15

    movq %rcx, %r12                     // service
    movq %rdx, %r13                     // op
    movq %r8, %r14                      // buffer
    movq %r9, %r15                      // length

    // Bounds: 0 <= length <= 4056 (24-byte header + payload <= 4080 slot cap)
    testq %r15, %r15
    js .Lres_inval
    cmpq $4056, %r15
    ja .Lres_inval
    testq %r15, %r15
    jz .Lres_buf_ok
    testq %r14, %r14
    jz .Lres_inval
.Lres_buf_ok:

    movabsq $0x803e180000, %rbx         // LaneResources (lane 7 = base + 6*0x40000)
    movl 0x2000(%rbx), %eax             // status page: disconnected
    testl %eax, %eax
    jnz .Lres_denied

    // Wait for free TX slot
    movl 0(%rbx), %edx                  // own head
    movl $1024, %r9d
.Lres_tx_wait:
    movl 0x1040(%rbx), %eax             // peer tail
    movl %edx, %r8d
    subl %eax, %r8d
    cmpl $16, %r8d
    jb .Lres_tx_ready
    movl 0x2000(%rbx), %eax
    testl %eax, %eax
    jnz .Lres_denied
    decl %r9d
    jnz .Lres_tx_spin
    movl $2, 128(%rbx)
    mfence
    movl 0x1040(%rbx), %eax
    movl %edx, %r8d
    subl %eax, %r8d
    cmpl $16, %r8d
    jb .Lres_tx_unpark
    pushq %rdx
    movl $1, %edi                       // RBT_RING_OP_WAIT
    movl $2, %esi                       // RBT_RING_WRITE
    xorl %edx, %edx
    call .Lres_doorbell
    popq %rdx
.Lres_tx_unpark:
    movl $0, 128(%rbx)
    movl $1024, %r9d
    jmp .Lres_tx_wait
.Lres_tx_spin:
    pause
    jmp .Lres_tx_wait

.Lres_tx_ready:
    // TX slot = base + ((3 + (head & 15)) << 12)
    movl %edx, %eax
    andl $15, %eax
    addl $3, %eax
    shlq $12, %rax
    addq %rbx, %rax

    movl $0x52530001, 0(%rax)           // TagNtResourceReq
    leal 24(%r15d), %ecx                // slot len = 24 + payloadLen
    movl %ecx, 4(%rax)
    movl $0, 8(%rax)                    // ticket = 0
    movl $0, 12(%rax)                   // reserved = 0

    // Resource request header at slot+16: le64 service, le64 op, le32 len, le32 flags
    movq %r12, 16(%rax)
    movq %r13, 24(%rax)
    movl %r15d, 32(%rax)
    movl $0, 36(%rax)

    testq %r15, %r15
    jz .Lres_publish_tx
    leaq 40(%rax), %rdi
    movq %r14, %rsi
    movq %r15, %rcx
    cld
    rep movsb

.Lres_publish_tx:
    incl %edx
    movl %edx, 0(%rbx)
    mfence
    movl 0x1080(%rbx), %eax             // peer waiting mask
    testl %eax, %eax
    jz .Lres_rx_begin
    movl $2, %edi                       // RBT_RING_OP_NOTIFY
    xorl %esi, %esi
    xorl %edx, %edx
    call .Lres_doorbell

.Lres_rx_begin:
    movl 64(%rbx), %edx                 // own tail
    movl $1024, %r9d
.Lres_rx_wait:
    movl 0x1000(%rbx), %eax             // peer head
    cmpl %edx, %eax
    jne .Lres_rx_ready
    movl 0x2000(%rbx), %eax
    testl %eax, %eax
    jnz .Lres_denied
    decl %r9d
    jnz .Lres_rx_spin
    movl $1, 128(%rbx)
    mfence
    movl 0x1000(%rbx), %eax
    cmpl %edx, %eax
    jne .Lres_rx_unpark
    pushq %rdx
    movl $1, %edi                       // RBT_RING_OP_WAIT
    movl $1, %esi                       // RBT_RING_READ
    xorl %edx, %edx
    call .Lres_doorbell
    popq %rdx
.Lres_rx_unpark:
    movl $0, 128(%rbx)
    movl $1024, %r9d
    jmp .Lres_rx_wait
.Lres_rx_spin:
    pause
    jmp .Lres_rx_wait

.Lres_rx_ready:
    // RX slot = base + ((19 + (tail & 15)) << 12)
    movl %edx, %eax
    andl $15, %eax
    addl $19, %eax
    shlq $12, %rax
    addq %rbx, %rax

    // TagNtResourceResp = 0x52530002: le64 result, le32 outLen, le32 reserved, payload
    cmpl $0x52530002, 0(%rax)
    jne .Lres_denied
    cmpl $16, 4(%rax)
    jb .Lres_denied

    movq 16(%rax), %r12                 // signed int64 result
    movl 24(%rax), %ecx                 // outLen
    testl %ecx, %ecx
    jz .Lres_release_rx
    cmpq %r15, %rcx                     // never write past caller buffer length
    ja .Lres_denied
    leaq 32(%rax), %rsi
    movq %r14, %rdi
    cld
    rep movsb

.Lres_release_rx:
    incl %edx
    movl %edx, 64(%rbx)
    mfence
    movl 0x1080(%rbx), %eax
    testl %eax, %eax
    jz .Lres_done
    movl $2, %edi                       // RBT_RING_OP_NOTIFY
    xorl %esi, %esi
    xorl %edx, %edx
    call .Lres_doorbell

.Lres_done:
    movq %r12, %rax
    popq %r15
    popq %r14
    popq %r13
    popq %r12
    popq %rsi
    popq %rdi
    popq %rbx
    retq

.Lres_inval:
    movq $-22, %rax                     // resInvalid
    jmp .Lres_pop

.Lres_denied:
    movq $-1, %rax                      // resDenied
.Lres_pop:
    popq %r15
    popq %r14
    popq %r13
    popq %r12
    popq %rsi
    popq %rdi
    popq %rbx
    retq

// The single SYSCALL instruction in this object: 0x10B0 doorbell/park slow path.
.Lres_doorbell:
    movl $0x10B0, %eax
    syscall
    retq
#endif
