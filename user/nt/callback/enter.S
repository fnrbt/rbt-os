#include <asm.inc>
#include <ksamd64.inc>

if CalloutFrameLength != 0x58
.error "callback wire buffer offset differs from the AMD64 callout frame size"
endif

.text
.globl EnterCallback
EnterCallback:
    /* RCX is the validated API number, RDX is the read-only callback table.
       Keep the local continuation; the wire supplies no stack or code pointers. */
    lea rax, [rsp + 8]
    cmp rax, qword ptr gs:[TeStackBase]
    ja .Lrefuse
    mov r8, rax
    and r8, -16
    sub r8, 8 + CalloutFrameLength
    /* Include room below the frame for dispatcher and leaf calls. */
    lea r9, [r8 - 0x100]
    cmp r9, qword ptr gs:[TeStackLimit]
    jb .Lrefuse

    mov r10, qword ptr gs:[TePeb]
    mov [r10 + PeKernelCallbackTable], rdx
    mov r10, [rsp]
    mov rsp, r8

    /* The dispatcher uses the four home slots as its own outgoing shadow space. */
    lea r9, [rsp + CalloutFrameLength]
    mov [rsp + CkBuffer], r9
    mov dword ptr [rsp + CkLength], 0
    mov [rsp + CkApiNumber], ecx
    mov [rsp + CkRip], r10
    mov [rsp + CkRsp], rax
    xor eax, eax
    mov ax, cs
    mov [rsp + CkRip + MfSegCs], rax
    pushfq
    pop rax
    mov [rsp + CkRip + MfEFlags], rax
    xor eax, eax
    mov ax, ss
    mov [rsp + CkRip + MfSegSs], rax
    jmp qword ptr [rip + __imp_KiUserCallbackDispatcher]

.Lrefuse:
    ret
