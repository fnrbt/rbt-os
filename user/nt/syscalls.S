.text

// Ring-3 <-> Ring-3 SPSC rbt_ring zero-syscall transport for NT session calls.
// Default path uses the 35-page rbt_ring mapped at RBT_RING_WORKER_BASE
// (0x803e000000): 0 syscalls while peer is active; 0x10B0 doorbell ONLY when
// peer's waiting mask is nonzero or when parking on an empty/full ring.
// Define RBT_LEGACY_EXCHANGE to build the cold 0x67 single-page fallback.

#ifdef RBT_LEGACY_EXCHANGE

.globl NtRecordCall
NtRecordCall:
    push %rdi
    push %rsi
    xor %edi, %edi
    mov %ecx, %esi
    mov $0x67, %eax
    syscall
    pop %rsi
    pop %rdi
    ret

#else

.globl NtRecordCall
NtRecordCall:
    push %rbx
    push %rdi
    push %rsi
    push %r12

    // Validate 12 <= length <= 64
    mov %ecx, %r12d
    cmp $12, %r12d
    jb .Lnt_inval
    cmp $64, %r12d
    ja .Lnt_inval

    movabs $0x803e000000, %rbx          // RBT_RING_WORKER_BASE (Lane 1)
    mov 0x2000(%rbx), %eax              // status page: disconnected
    test %eax, %eax
    jnz .Lnt_pipe

    // Wait for a free TX slot (own_head - peer_tail < 16)
    mov 0(%rbx), %edx                   // own head
    mov $1024, %r9d
.Lnt_tx_wait:
    mov 0x1040(%rbx), %eax              // peer tail
    mov %edx, %r8d
    sub %eax, %r8d
    cmp $16, %r8d
    jb .Lnt_tx_ready
    mov 0x2000(%rbx), %eax
    test %eax, %eax
    jnz .Lnt_pipe
    dec %r9d
    jnz .Lnt_tx_spin
    // Park via 0x10B0 OP_WAIT(WRITE=2)
    movl $2, 128(%rbx)
    mfence
    mov 0x1040(%rbx), %eax
    mov %edx, %r8d
    sub %eax, %r8d
    cmp $16, %r8d
    jb .Lnt_tx_unpark
    push %rdx
    mov $1, %edi                        // RBT_RING_OP_WAIT
    mov $2, %esi                        // RBT_RING_WRITE
    xor %edx, %edx
    mov $0x10B0, %eax
    syscall
    pop %rdx
.Lnt_tx_unpark:
    movl $0, 128(%rbx)
    mov $1024, %r9d
    jmp .Lnt_tx_wait
.Lnt_tx_spin:
    pause
    jmp .Lnt_tx_wait

.Lnt_tx_ready:
    // TX slot address = base + ((3 + (head & 15)) << 12)
    mov %edx, %eax
    and $15, %eax
    add $3, %eax
    shl $12, %rax
    add %rbx, %rax

    movl $0x4E540001, 0(%rax)           // TagNtSessionReq
    mov %r12d, 4(%rax)                  // len
    movl $0, 8(%rax)                    // ticket = 0
    movl $0, 12(%rax)                   // reserved = 0

    // Copy record from Exchange (0x8000030000) into TX slot payload (+16)
    lea 16(%rax), %rdi
    movabs $0x8000030000, %rsi
    mov %r12d, %ecx
    cld
    rep movsb

    // Publish own_head, mfence, notify ONLY if peer waiting != 0
    inc %edx
    mov %edx, 0(%rbx)
    mfence
    mov 0x1080(%rbx), %eax              // peer waiting mask
    test %eax, %eax
    jz .Lnt_rx_begin
    mov $2, %edi                        // RBT_RING_OP_NOTIFY
    xor %esi, %esi
    xor %edx, %edx
    mov $0x10B0, %eax
    syscall

.Lnt_rx_begin:
    // Wait for reply (peer_head != own_tail)
    mov 64(%rbx), %edx                  // own tail
    mov $1024, %r9d
.Lnt_rx_wait:
    mov 0x1000(%rbx), %eax              // peer head
    cmp %edx, %eax
    jne .Lnt_rx_ready
    mov 0x2000(%rbx), %eax
    test %eax, %eax
    jnz .Lnt_pipe
    dec %r9d
    jnz .Lnt_rx_spin
    // Park via 0x10B0 OP_WAIT(READ=1)
    movl $1, 128(%rbx)
    mfence
    mov 0x1000(%rbx), %eax
    cmp %edx, %eax
    jne .Lnt_rx_unpark
    push %rdx
    mov $1, %edi                        // RBT_RING_OP_WAIT
    mov $1, %esi                        // RBT_RING_READ
    xor %edx, %edx
    mov $0x10B0, %eax
    syscall
    pop %rdx
.Lnt_rx_unpark:
    movl $0, 128(%rbx)
    mov $1024, %r9d
    jmp .Lnt_rx_wait
.Lnt_rx_spin:
    pause
    jmp .Lnt_rx_wait

.Lnt_rx_ready:
    // RX slot address = base + ((19 + (tail & 15)) << 12)
    mov %edx, %eax
    and $15, %eax
    add $19, %eax
    shl $12, %rax
    add %rbx, %rax

    // Validate tag == TagNtSessionResp and len == 8
    cmpl $0x4E540002, 0(%rax)
    jne .Lnt_pipe
    cmpl $8, 4(%rax)
    jne .Lnt_pipe
    mov 16(%rax), %r12                  // 64-bit (status | (value << 32))

    // Publish own_tail, mfence, notify ONLY if peer waiting != 0
    inc %edx
    mov %edx, 64(%rbx)
    mfence
    mov 0x1080(%rbx), %eax
    test %eax, %eax
    jz .Lnt_done
    mov $2, %edi                        // RBT_RING_OP_NOTIFY
    xor %esi, %esi
    xor %edx, %edx
    mov $0x10B0, %eax
    syscall

.Lnt_done:
    mov %r12, %rax
    pop %r12
    pop %rsi
    pop %rdi
    pop %rbx
    ret

.Lnt_inval:
    mov $0xC000000D, %eax               // STATUS_INVALID_PARAMETER
    pop %r12
    pop %rsi
    pop %rdi
    pop %rbx
    ret

.Lnt_pipe:
    mov $0xC0000008, %eax               // STATUS_INVALID_HANDLE
    pop %r12
    pop %rsi
    pop %rdi
    pop %rbx
    ret

#endif

.globl NtMapCall
NtMapCall:
    push %rdi
    push %rsi
    mov %ecx, %edi
    mov %edx, %esi
    mov $0x68, %eax
    syscall
    pop %rsi
    pop %rdi
    ret

.globl NtUnmapCall
NtUnmapCall:
    push %rdi
    mov %rcx, %rdi
    mov $0x69, %eax
    syscall
    pop %rdi
    ret

.globl NtVmCall
NtVmCall:
    push %rdi
    push %rsi
    mov %ecx, %edi
    mov %rdx, %rsi
    mov %r8, %rdx
    mov %r9d, %r8d
    mov $0x6a, %eax
    syscall
    pop %rsi
    pop %rdi
    ret

.globl NtExitCall
NtExitCall:
    push %rdi
    mov %ecx, %edi
    mov $0x62, %eax
    syscall
    pop %rdi
    ret

/* SYS_FUTEX (0x64) doorbell: Win64 (rcx=op, rdx=uaddr, r8=arg2, r9=arg3)
 * -> RBT SysV syscall (rdi=op, rsi=uaddr, rdx=arg2, r10=arg3, r8=0). */
.globl NtFutexCall
NtFutexCall:
    push %rdi
    push %rsi
    mov %rcx, %rdi
    mov %rdx, %rsi
    mov %r8, %rdx
    mov %r9, %r10
    xor %r8d, %r8d
    mov $0x64, %eax
    syscall
    pop %rsi
    pop %rdi
    ret

/* Rare fallback when the RO clock page is unmapped or invalid (0x66 qpcRequest). */
.globl NtQpcFallbackCall
NtQpcFallbackCall:
    push %rdi
    mov $0x39000004, %edi
    mov $0x66, %eax
    syscall
    pop %rdi
    ret
