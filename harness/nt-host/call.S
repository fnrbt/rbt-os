/* SysV (target, words, count) -> Microsoft x64. No stack-argument cap
 * independent of the service lists. Count was checked by the dispatcher. */
.text
.globl call_native
.type call_native,@function
call_native:
    push %rbp
    mov %rsp, %rbp
    mov %rdi, %r11
    mov %edx, %edx
    sub $32, %rsp
    cmp $4, %edx
    jbe .Lregs
    lea -4(%rdx), %ecx
    lea 0(,%rcx,8), %rax
    sub %rax, %rsp
    and $-16, %rsp
    lea 32(%rsp), %rdi
    add $32, %rsi
    rep movsq
    sub %rax, %rsi
    sub $32, %rsi
.Lregs:
    test %edx, %edx
    jz .Lenter
    mov (%rsi), %rcx
    cmp $1, %edx
    je .Lenter
    cmp $3, %edx
    jb .Lsecond
    mov 16(%rsi), %r8
    je .Lsecond
    mov 24(%rsi), %r9
.Lsecond:
    mov 8(%rsi), %rdx
.Lenter:
    call *%r11
    leave
    ret
.size call_native, .-call_native
.section .note.GNU-stack,"",@progbits
