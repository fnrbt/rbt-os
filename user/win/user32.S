.text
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
