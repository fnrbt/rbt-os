/* Scalar F# experiment only. call_raw1 uses the SysV argument in RDI. */
    mov $0x66, %eax
    syscall
    ret

/* Same entry offset as the C bridges. RBT <main> takes its own context
 * in RDI. The private page holds the context, with an empty heap after
 * it; this profile has neither a collector nor allocation helpers. */
.org 64, 0xcc
    sub $8, %rsp
    movabs $0x8000030000, %rdi
    lea 2048(%rdi), %rax
    mov %rax, 48(%rdi)
    add $16, %rax
    mov %rax, 0(%rdi)
    mov %rax, 8(%rdi)
    call *%rsi
    mov %eax, %edi
    mov $0x62, %eax
    syscall
    ud2
