.text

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
