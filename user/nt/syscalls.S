.text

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
