.text
#ifdef REPORT
.globl Sample
Sample:
    mov %rcx, %r10
    mov $0x10070, %eax
    syscall
    ret
#else
.org 64, 0xcc
    sub $40, %rsp
    mov %edi, %ecx
    call *%rsi
    mov %eax, %edi
    mov $0x10062, %eax
    syscall
    ud2
#endif
