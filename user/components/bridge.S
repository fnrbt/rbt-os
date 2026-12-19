/* Offset 0: the only imported symbol, emit(offset, length). */
#ifdef WIN64
    push %rdi
    push %rsi
    mov %ecx, %edi
    mov %edx, %esi
#else
    mov %edi, %edi
    mov %esi, %esi
#endif
    mov $0x65, %eax
    syscall
#ifdef WIN64
    pop %rsi
    pop %rdi
#endif
    ret

/* Offset 64: the composer supplies mode in RDI and the export in RSI.
 * Reserve Win64 shadow space and align the stack for either ABI. */
.org 64, 0xcc
    sub $40, %rsp
#ifdef WIN64
    mov %edi, %ecx
#endif
    call *%rsi
    mov %eax, %edi
    mov $0x62, %eax
    syscall
    ud2
