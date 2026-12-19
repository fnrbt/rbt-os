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
