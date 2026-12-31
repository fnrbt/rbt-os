.text

// Ring-3 <-> Ring-3 SPSC rbt_ring zero-syscall transport for User32 WindowCall.
// Default path enqueues the 32-byte window request directly onto LanePrismSurface
// (0x803e040000): 0 syscalls while Prism is active; 0x10B0 doorbell ONLY when
// peer's waiting mask is nonzero.
// Define RBT_LEGACY_EXCHANGE to build the cold 0x6b/0x1006b Exchange fallback.

#ifdef RBT_LEGACY_EXCHANGE

.globl WindowCall
WindowCall:
    push %rdi
    push %rsi
    mov %rcx, %rsi
    movabs $0x8000030000, %rdi
    mov $4, %ecx
    cld
    rep movsq
    xor %edi, %edi
    mov $32, %esi
#ifdef APP_DESKTOP
    mov $0x1006b, %eax
#else
    mov $0x6b, %eax
#endif
    syscall
    pop %rsi
    pop %rdi
    ret

#else

.globl WindowCall
WindowCall:
    push %rbx
    push %rdi
    push %rsi
    push %r12

    mov %rcx, %r12                      // const uint32_t *words (32 bytes)
    movabs $0x803e040000, %rbx          // LanePrismSurface (lane 2 = base + 0x40000)

    mov 0x2000(%rbx), %eax              // disconnected?
    test %eax, %eax
    jnz .Lwin_err

    // Wait for free TX slot
    mov 0(%rbx), %edx
    mov $1024, %r9d
.Lwin_tx_wait:
    mov 0x1040(%rbx), %eax
    mov %edx, %r8d
    sub %eax, %r8d
    cmp $16, %r8d
    jb .Lwin_tx_ready
    mov 0x2000(%rbx), %eax
    test %eax, %eax
    jnz .Lwin_err
    dec %r9d
    jnz .Lwin_tx_spin
    movl $2, 128(%rbx)
    mfence
    mov 0x1040(%rbx), %eax
    mov %edx, %r8d
    sub %eax, %r8d
    cmp $16, %r8d
    jb .Lwin_tx_unpark
    push %rdx
    mov $1, %edi                        // RBT_RING_OP_WAIT
    mov $2, %esi                        // RBT_RING_WRITE
    xor %edx, %edx
    mov $0x10B0, %eax
    syscall
    pop %rdx
.Lwin_tx_unpark:
    movl $0, 128(%rbx)
    mov $1024, %r9d
    jmp .Lwin_tx_wait
.Lwin_tx_spin:
    pause
    jmp .Lwin_tx_wait

.Lwin_tx_ready:
    mov %edx, %eax
    and $15, %eax
    add $3, %eax
    shl $12, %rax
    add %rbx, %rax

    movl $0x574E0001, 0(%rax)           // TagNtWindowReq
    movl $32, 4(%rax)
    movl $0, 8(%rax)
    movl $0, 12(%rax)

    lea 16(%rax), %rdi
    mov %r12, %rsi
    mov $4, %ecx
    cld
    rep movsq                           // copy 32 bytes directly into TX slot

    inc %edx
    mov %edx, 0(%rbx)
    mfence
    mov 0x1080(%rbx), %eax
    test %eax, %eax
    jz .Lwin_rx_begin
    mov $2, %edi                        // RBT_RING_OP_NOTIFY
    xor %esi, %esi
    xor %edx, %edx
    mov $0x10B0, %eax
    syscall

.Lwin_rx_begin:
    mov 64(%rbx), %edx
    mov $1024, %r9d
.Lwin_rx_wait:
    mov 0x1000(%rbx), %eax
    cmp %edx, %eax
    jne .Lwin_rx_ready
    mov 0x2000(%rbx), %eax
    test %eax, %eax
    jnz .Lwin_err
    dec %r9d
    jnz .Lwin_rx_spin
    movl $1, 128(%rbx)
    mfence
    mov 0x1000(%rbx), %eax
    cmp %edx, %eax
    jne .Lwin_rx_unpark
    push %rdx
    mov $1, %edi                        // RBT_RING_OP_WAIT
    mov $1, %esi                        // RBT_RING_READ
    xor %edx, %edx
    mov $0x10B0, %eax
    syscall
    pop %rdx
.Lwin_rx_unpark:
    movl $0, 128(%rbx)
    mov $1024, %r9d
    jmp .Lwin_rx_wait
.Lwin_rx_spin:
    pause
    jmp .Lwin_rx_wait

.Lwin_rx_ready:
    mov %edx, %eax
    and $15, %eax
    add $19, %eax
    shl $12, %rax
    add %rbx, %rax

    cmpl $0x574E0002, 0(%rax)           // TagNtWindowResp
    jne .Lwin_err
    cmpl $8, 4(%rax)
    jne .Lwin_err
    mov 16(%rax), %r12

    inc %edx
    mov %edx, 64(%rbx)
    mfence
    mov 0x1080(%rbx), %eax
    test %eax, %eax
    jz .Lwin_done
    mov $2, %edi                        // RBT_RING_OP_NOTIFY
    xor %esi, %esi
    xor %edx, %edx
    mov $0x10B0, %eax
    syscall

.Lwin_done:
    mov %r12, %rax
    pop %r12
    pop %rsi
    pop %rdi
    pop %rbx
    ret

.Lwin_err:
    mov $-1, %rax
    pop %r12
    pop %rsi
    pop %rdi
    pop %rbx
    ret

#endif
