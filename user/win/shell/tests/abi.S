// int64_t WINAPI CallChecked(void *function, const int64_t arguments[6])
//
// Call a Win64 function of six arguments with a known value in every nonvolatile register.
// Returns its result, or -1 if one of those registers changed.
    .text
    .globl CallChecked
CallChecked:
    .irp r, rbx, rbp, rsi, rdi, r12, r13, r14, r15
    push %\r
    .endr
    sub $0xe8, %rsp             // Shadow space, two arguments, the result, xmm6 to xmm15
    .irp n, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15
    movdqa %xmm\n, 0x40+16*(\n-6)(%rsp)
    .endr
    mov %rcx, %rax
    mov %rdx, %r10
    mov 32(%r10), %r11
    mov %r11, 0x20(%rsp)
    mov 40(%r10), %r11
    mov %r11, 0x28(%rsp)
    mov (%r10), %rcx
    mov 8(%r10), %rdx
    mov 16(%r10), %r8
    mov 24(%r10), %r9
    movabs $0x5a00112233445566, %rbx
    .irp r, rbp, rsi, rdi, r12, r13, r14, r15
    lea 1(%rbx), %\r
    .endr
    .irp n, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15
    movq %rbx, %xmm\n
    punpcklqdq %xmm\n, %xmm\n
    .endr
    call *%rax
    mov %rax, 0x30(%rsp)
    movabs $0x5a00112233445566, %rax
    movq %rax, %xmm0
    punpcklqdq %xmm0, %xmm0
    pxor %xmm1, %xmm1
    .irp n, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15
    pxor %xmm0, %xmm\n
    por %xmm\n, %xmm1
    .endr
    movq %xmm1, %rcx
    psrldq $8, %xmm1
    movq %xmm1, %rdx
    or %rdx, %rcx
    xor %rax, %rbx
    or %rbx, %rcx
    inc %rax
    .irp r, rbp, rsi, rdi, r12, r13, r14, r15
    xor %rax, %\r
    or %\r, %rcx
    .endr
    mov 0x30(%rsp), %rax
    test %rcx, %rcx
    jz 1f
    mov $-1, %rax
1:  .irp n, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15
    movdqa 0x40+16*(\n-6)(%rsp), %xmm\n
    .endr
    add $0xe8, %rsp
    .irp r, r15, r14, r13, r12, rdi, rsi, rbp, rbx
    pop %\r
    .endr
    ret
