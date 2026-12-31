.text

// Ring-3 <-> Ring-3 SPSC rbt_ring zero-syscall transport for CSR calls.
// Default path replaces single-page 0x1006c Exchange traps with the 35-page
// rbt_ring mapped at RBT_RING_WORKER_BASE (0x803e000000): 0 syscalls while
// peer is active; 0x10B0 doorbell ONLY when peer's waiting mask is nonzero.
// Define RBT_LEGACY_EXCHANGE to build the cold 0x1006c fallback.

#ifdef RBT_LEGACY_EXCHANGE

.globl CsrTrap
CsrTrap:
    push %rdi
    push %rsi
    mov %ecx, %edi
    mov %edx, %esi
    mov $0x1006c, %eax
    syscall
    pop %rsi
    pop %rdi
    ret

#else

.globl CsrTrap
CsrTrap:
    push %rbx
    push %rdi
    push %rsi
    push %r12
    push %r13
    push %r14

    mov %ecx, %r12d                     // op: 0=OPEN, 1=CALL, 2=CLOSE
    mov %edx, %r13d                     // length (for CALL: 64..376)

    movabs $0x803e000000, %rbx          // RBT_RING_WORKER_BASE
    mov 0x2000(%rbx), %eax              // status page: disconnected
    test %eax, %eax
    jnz .Lcsr_disc

    // Determine tag & validate op/length
    cmp $0, %r12d
    je .Lcsr_op_open
    cmp $2, %r12d
    je .Lcsr_op_close
    cmp $1, %r12d
    jne .Lcsr_inval
    cmp $64, %r13d
    jb .Lcsr_inval
    cmp $376, %r13d
    ja .Lcsr_inval
    mov $0x43530001, %r14d              // TagNtCsrCall
    jmp .Lcsr_wait_tx

.Lcsr_op_open:
    test %r13d, %r13d
    jnz .Lcsr_inval
    mov $0x43530000, %r14d              // TagNtCsrOpen
    jmp .Lcsr_wait_tx

.Lcsr_op_close:
    test %r13d, %r13d
    jnz .Lcsr_inval
    mov $0x43530002, %r14d              // TagNtCsrClose

.Lcsr_wait_tx:
    mov 0(%rbx), %edx                   // own head
    mov $1024, %r9d
.Lcsr_tx_loop:
    mov 0x1040(%rbx), %eax              // peer tail
    mov %edx, %r8d
    sub %eax, %r8d
    cmp $16, %r8d
    jb .Lcsr_tx_ready
    mov 0x2000(%rbx), %eax
    test %eax, %eax
    jnz .Lcsr_disc
    dec %r9d
    jnz .Lcsr_tx_spin
    movl $2, 128(%rbx)
    mfence
    mov 0x1040(%rbx), %eax
    mov %edx, %r8d
    sub %eax, %r8d
    cmp $16, %r8d
    jb .Lcsr_tx_unpark
    push %rdx
    mov $1, %edi                        // RBT_RING_OP_WAIT
    mov $2, %esi                        // RBT_RING_WRITE
    xor %edx, %edx
    mov $0x10B0, %eax
    syscall
    pop %rdx
.Lcsr_tx_unpark:
    movl $0, 128(%rbx)
    mov $1024, %r9d
    jmp .Lcsr_tx_loop
.Lcsr_tx_spin:
    pause
    jmp .Lcsr_tx_loop

.Lcsr_tx_ready:
    // TX slot address = base + ((3 + (head & 15)) << 12)
    mov %edx, %eax
    and $15, %eax
    add $3, %eax
    shl $12, %rax
    add %rbx, %rax

    mov %r14d, 0(%rax)                  // tag
    movl $0, 8(%rax)                    // ticket = 0
    movl $0, 12(%rax)                   // reserved = 0

    cmp $1, %r12d
    jne .Lcsr_empty_payload

    // CALL payload: le32 msgLen, le32 capLen, msgBytes[msgLen], capBytes[capLen]
    movabs $0x8000030000, %rsi          // CSR_EXCHANGE
    xor %r8d, %r8d                      // capLen = 0
    cmpl $512, 40(%rsi)                 // CsrCaptureData == CAPTURE_START?
    jne .Lcsr_pack_call
    cmpl $0, 44(%rsi)
    jne .Lcsr_pack_call
    mov 512(%rsi), %r8d                 // capture->Size
    cmp $3072, %r8d
    ja .Lcsr_inval

.Lcsr_pack_call:
    mov %r13d, 16(%rax)                 // msgLen
    mov %r8d, 20(%rax)                  // capLen
    lea 8(%r13d, %r8d, 1), %ecx         // total = 8 + msgLen + capLen
    mov %ecx, 4(%rax)                   // slot len

    lea 24(%rax), %rdi                  // dst = slot + 24
    mov %r13d, %ecx
    cld
    rep movsb                           // copy msgBytes

    test %r8d, %r8d
    jz .Lcsr_publish_tx
    movabs $0x8000030200, %rsi          // CSR_EXCHANGE + 512
    mov %r8d, %ecx
    rep movsb                           // copy captureBytes
    jmp .Lcsr_publish_tx

.Lcsr_empty_payload:
    movl $0, 4(%rax)                    // slot len = 0

.Lcsr_publish_tx:
    inc %edx
    mov %edx, 0(%rbx)
    mfence
    mov 0x1080(%rbx), %eax              // peer waiting mask
    test %eax, %eax
    jz .Lcsr_wait_rx
    mov $2, %edi                        // RBT_RING_OP_NOTIFY
    xor %esi, %esi
    xor %edx, %edx
    mov $0x10B0, %eax
    syscall

.Lcsr_wait_rx:
    mov 64(%rbx), %edx                  // own tail
    mov $1024, %r9d
.Lcsr_rx_loop:
    mov 0x1000(%rbx), %eax              // peer head
    cmp %edx, %eax
    jne .Lcsr_rx_ready
    mov 0x2000(%rbx), %eax
    test %eax, %eax
    jnz .Lcsr_disc
    dec %r9d
    jnz .Lcsr_rx_spin
    movl $1, 128(%rbx)
    mfence
    mov 0x1000(%rbx), %eax
    cmp %edx, %eax
    jne .Lcsr_rx_unpark
    push %rdx
    mov $1, %edi                        // RBT_RING_OP_WAIT
    mov $1, %esi                        // RBT_RING_READ
    xor %edx, %edx
    mov $0x10B0, %eax
    syscall
    pop %rdx
.Lcsr_rx_unpark:
    movl $0, 128(%rbx)
    mov $1024, %r9d
    jmp .Lcsr_rx_loop
.Lcsr_rx_spin:
    pause
    jmp .Lcsr_rx_loop

.Lcsr_rx_ready:
    // RX slot = base + ((19 + (tail & 15)) << 12)
    mov %edx, %eax
    and $15, %eax
    add $19, %eax
    shl $12, %rax
    add %rbx, %rax

    // TagNtCsrResp = 0x43530003: le32 status, le32 outMsgLen, le32 outCapLen, msg, cap
    cmpl $0x43530003, 0(%rax)
    jne .Lcsr_disc
    mov 4(%rax), %r8d
    cmp $12, %r8d
    jb .Lcsr_disc

    mov 16(%rax), %r12d                 // ntStatus
    mov 20(%rax), %r13d                 // outMsgLen
    mov 24(%rax), %r14d                 // outCapLen

    // Bounds check outMsgLen <= 376, outCapLen <= 3072
    cmp $376, %r13d
    ja .Lcsr_disc
    cmp $3072, %r14d
    ja .Lcsr_disc

    lea 28(%rax), %rsi                  // src = slot + 28
    test %r13d, %r13d
    jz .Lcsr_copy_cap
    movabs $0x8000030000, %rdi
    mov %r13d, %ecx
    cld
    rep movsb

.Lcsr_copy_cap:
    test %r14d, %r14d
    jz .Lcsr_release_rx
    movabs $0x8000030200, %rdi
    mov %r14d, %ecx
    cld
    rep movsb

.Lcsr_release_rx:
    inc %edx
    mov %edx, 64(%rbx)
    mfence
    mov 0x1080(%rbx), %eax
    test %eax, %eax
    jz .Lcsr_done
    mov $2, %edi                        // RBT_RING_OP_NOTIFY
    xor %esi, %esi
    xor %edx, %edx
    mov $0x10B0, %eax
    syscall

.Lcsr_done:
    mov %r12d, %eax
    pop %r14
    pop %r13
    pop %r12
    pop %rsi
    pop %rdi
    pop %rbx
    ret

.Lcsr_inval:
    mov $0xC000000D, %eax               // STATUS_INVALID_PARAMETER
    pop %r14
    pop %r13
    pop %r12
    pop %rsi
    pop %rdi
    pop %rbx
    ret

.Lcsr_disc:
    mov $0xC0000037, %eax               // STATUS_PORT_DISCONNECTED
    pop %r14
    pop %r13
    pop %r12
    pop %rsi
    pop %rdi
    pop %rbx
    ret

#endif
