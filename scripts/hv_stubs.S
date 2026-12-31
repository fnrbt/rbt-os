# Hypervisor world-switch stubs for services/virtualization/hv_*.fs (track H).
# Regenerate the byte arrays with scripts/hv_stubs.sh (GNU as).
# Entry ABI = fsc closure call: RDI = fake closure (ignored), RSI = arg.
# vCPU block (RSI) offsets:
#   0x00..0x78 guest RAX RCX RDX RBX (RSP unused) RBP RSI RDI R8..R15
#   0x80 VMCB pa (SVM)   0x88 host VMSAVE page pa (SVM)   0x90 guest CR2 (VMX)
#   0xA0 VMX launched    0xA8 guest XCR0   0xB0 host XCR0   0xB8 VMX fail RFLAGS
#   0xC0 guest xsave area   0xC8 host xsave area   0xD0 1 = XSAVE, 0 = FXSAVE
#   0x280..0x298 guest DR0..DR3   0x2A0 guest DR6 (VMX)
        .intel_syntax noprefix
        .code64
        .text

.macro FPU_ENTER
        cmp qword ptr [rsi+0xD0], 0
        je 91f
        mov rcx, [rsi+0xC8]
        mov eax, -1
        mov edx, -1
        xsave64 [rcx]
        mov rax, [rsi+0xA8]
        cmp rax, [rsi+0xB0]
        je 95f                      # same XCR0: skip XSETBV (it always exits)
        mov rdx, rax
        shr rdx, 32
        xor ecx, ecx
        xsetbv
95:     mov rcx, [rsi+0xC0]
        mov eax, -1
        mov edx, -1
        xrstor64 [rcx]
        jmp 92f
91:     mov rcx, [rsi+0xC8]
        fxsave64 [rcx]
        mov rcx, [rsi+0xC0]
        fxrstor64 [rcx]
92:
.endm

.macro FPU_EXIT
        cmp qword ptr [rsi+0xD0], 0
        je 93f
        mov rcx, [rsi+0xC0]
        mov eax, -1
        mov edx, -1
        xsave64 [rcx]
        mov rax, [rsi+0xB0]
        cmp rax, [rsi+0xA8]
        je 96f
        mov rdx, rax
        shr rdx, 32
        xor ecx, ecx
        xsetbv
96:     mov rcx, [rsi+0xC8]
        mov eax, -1
        mov edx, -1
        xrstor64 [rcx]
        jmp 94f
93:     mov rcx, [rsi+0xC0]
        fxsave64 [rcx]
        mov rcx, [rsi+0xC8]
        fxrstor64 [rcx]
94:
.endm

# DR0..DR3 are not in either hardware save area. SVM switches DR6/DR7
# from the VMCB; VMX switches DR7 from the VMCS and leaves DR6 to us.
# Keep host addresses/status on the host stack and disarm host breakpoints
# while guest addresses are installed. rcx is dead at each call site.
.macro DEBUG_ENTER vmx=0
        mov rcx, dr7
        push rcx
        mov ecx, 0x400
        mov dr7, rcx
        mov rcx, dr6
        push rcx
.if \vmx
        mov rcx, [rsi+0x2A0]
        mov dr6, rcx
.endif
        mov rcx, dr0
        push rcx
        mov rcx, [rsi+0x280]
        mov dr0, rcx
        mov rcx, dr1
        push rcx
        mov rcx, [rsi+0x288]
        mov dr1, rcx
        mov rcx, dr2
        push rcx
        mov rcx, [rsi+0x290]
        mov dr2, rcx
        mov rcx, dr3
        push rcx
        mov rcx, [rsi+0x298]
        mov dr3, rcx
.endm

.macro DEBUG_EXIT vmx=0
        mov rcx, dr3
        mov [rsi+0x298], rcx
        pop rcx
        mov dr3, rcx
        mov rcx, dr2
        mov [rsi+0x290], rcx
        pop rcx
        mov dr2, rcx
        mov rcx, dr1
        mov [rsi+0x288], rcx
        pop rcx
        mov dr1, rcx
        mov rcx, dr0
        mov [rsi+0x280], rcx
        pop rcx
        mov dr0, rcx
.if \vmx
        mov rcx, dr6
        mov [rsi+0x2A0], rcx
.endif
        pop rcx
        mov dr6, rcx
        pop rcx
        mov dr7, rcx
.endm

.macro LOAD_GUEST
        mov rcx, [rsi+0x08]
        mov rdx, [rsi+0x10]
        mov rbx, [rsi+0x18]
        mov rbp, [rsi+0x28]
        mov rdi, [rsi+0x38]
        mov r8,  [rsi+0x40]
        mov r9,  [rsi+0x48]
        mov r10, [rsi+0x50]
        mov r11, [rsi+0x58]
        mov r12, [rsi+0x60]
        mov r13, [rsi+0x68]
        mov r14, [rsi+0x70]
        mov r15, [rsi+0x78]
.endm

.macro STORE_GUEST
        mov [rsi+0x08], rcx
        mov [rsi+0x10], rdx
        mov [rsi+0x18], rbx
        mov [rsi+0x28], rbp
        mov [rsi+0x38], rdi
        mov [rsi+0x40], r8
        mov [rsi+0x48], r9
        mov [rsi+0x50], r10
        mov [rsi+0x58], r11
        mov [rsi+0x60], r12
        mov [rsi+0x68], r13
        mov [rsi+0x70], r14
        mov [rsi+0x78], r15
.endm

# ---------------------------------------------------------------- SVM
        .globl svm_run
svm_run:
        push rbx
        push rbp
        push r12
        push r13
        push r14
        push r15
        pushfq
        clgi
        sti                         # GIF=0 holds interrupts; V_INTR_MASKING uses host IF
        FPU_ENTER
        DEBUG_ENTER
        mov rax, [rsi+0x88]
        vmsave rax
        mov rax, [rsi+0x80]
        vmload rax
        mov rcx, [rsi]
        mov [rax+0x5F8], rcx        # guest RAX lives in the VMCB
        push rsi
        LOAD_GUEST
        mov rsi, [rsi+0x30]
        vmrun rax
        xchg rsi, [rsp]
        STORE_GUEST
        pop qword ptr [rsi+0x30]
        mov rcx, [rax+0x5F8]
        mov [rsi], rcx
        vmsave rax
        mov rax, [rsi+0x88]
        vmload rax
        DEBUG_EXIT
        FPU_EXIT
        stgi                        # pending host interrupts are taken here
        popfq
        xor eax, eax
        pop r15
        pop r14
        pop r13
        pop r12
        pop rbp
        pop rbx
        ret

# ---------------------------------------------------------------- VMX
        .globl vmx_run
vmx_run:
        push rbx
        push rbp
        push r12
        push r13
        push r14
        push r15
        pushfq
        cli
        FPU_ENTER
        DEBUG_ENTER 1
        mov rax, [rsi+0x90]
        mov cr2, rax
        push rsi
        mov rax, 0x6C14             # HOST_RSP
        vmwrite rax, rsp
        cmp qword ptr [rsi+0xA0], 0
        mov rax, [rsi]
        LOAD_GUEST
        mov rsi, [rsi+0x30]
        jne 1f
        vmlaunch
        jmp 2f
1:      vmresume
2:      pushfq
        mov rsi, [rsp+8]
        pop qword ptr [rsi+0xB8]
        add rsp, 8
        DEBUG_EXIT 1
        FPU_EXIT
        popfq
        mov eax, 1
        jmp 3f
        .globl vmx_exit
vmx_exit:
        xchg rsi, [rsp]
        mov [rsi], rax
        STORE_GUEST
        pop qword ptr [rsi+0x30]
        mov rax, cr2
        mov [rsi+0x90], rax
        mov qword ptr [rsi+0xA0], 1
        DEBUG_EXIT 1
        FPU_EXIT
        popfq
        xor eax, eax
3:      pop r15
        pop r14
        pop r13
        pop r12
        pop rbp
        pop rbx
        ret

# ---------------------------------------------------------------- helpers
# cpuid: [rsi]=leaf [rsi+8]=subleaf -> [rsi+16]=eax [+24]=ebx [+32]=ecx [+40]=edx
        .globl hv_cpuid
hv_cpuid:
        push rbx
        mov eax, [rsi]
        mov ecx, [rsi+8]
        cpuid
        mov [rsi+16], rax
        mov [rsi+24], rbx
        mov [rsi+32], rcx
        mov [rsi+40], rdx
        pop rbx
        ret

# sgdt [rsi], sidt [rsi+16]; TR, SS, DS, ES, FS, GS selectors at +32..+72
        .globl hv_sysregs
hv_sysregs:
        sgdt [rsi]
        sidt [rsi+16]
        xor eax, eax
        str ax
        mov [rsi+32], rax
        mov ax, ss
        mov [rsi+40], rax
        mov ax, ds
        mov [rsi+48], rax
        mov ax, es
        mov [rsi+56], rax
        mov ax, fs
        mov [rsi+64], rax
        mov ax, gs
        mov [rsi+72], rax
        xor eax, eax
        ret

        .globl hv_xgetbv
hv_xgetbv:
        xor ecx, ecx
        xgetbv
        shl rdx, 32
        or rax, rdx
        ret

# xsetbv(0, rsi)
        .globl hv_xsetbv
hv_xsetbv:
        mov rax, rsi
        mov rdx, rsi
        shr rdx, 32
        xor ecx, ecx
        xsetbv
        xor eax, eax
        ret

# VMX instruction helpers (the fsc cpu_vm* intrinsics are not used: see
# HYPERVISOR.md). Status: rax = 0 ok, 1 = VMfailInvalid (CF), 2 = VMfailValid (ZF).
# vmwrite: [rsi] = field, [rsi+8] = value
        .globl hv_vmwrite
hv_vmwrite:
        mov rax, [rsi]
        mov rcx, [rsi+8]
        vmwrite rax, rcx
        jmp 8f
# vmread: [rsi] = field -> rax = value ([rsi+8] = status: 0 ok, 1 VMfailInvalid CF, 2 VMfailValid ZF)
        .globl hv_vmread
hv_vmread:
        mov rcx, [rsi]
        vmread rax, rcx
        mov qword ptr [rsi+8], 0
        jc 1f
        jz 2f
        ret
1:      mov qword ptr [rsi+8], 1
        xor eax, eax
        ret
2:      mov qword ptr [rsi+8], 2
        xor eax, eax
        ret
# vmxon / vmptrld / vmclear: [rsi] = physical address
        .globl hv_vmxon
hv_vmxon:
        vmxon [rsi]
        jmp 8f
        .globl hv_vmptrld
hv_vmptrld:
        vmptrld [rsi]
        jmp 8f
        .globl hv_vmclear
hv_vmclear:
        vmclear [rsi]
        jmp 8f
# invept: [rsi] = type, [rsi+8] = 16-byte descriptor
        .globl hv_invept
hv_invept:
        mov rax, [rsi]
        invept rax, [rsi+8]
8:      mov eax, 0
        jnc 9f
        mov eax, 1
9:      jnz 10f
        mov eax, 2
10:     ret

# ---------------------------------------------------------------- test guest
# Copied into guest RAM at GPA 0x100000 (entered in 64-bit mode, RSP set):
# prints over COM1, takes an x2APIC TSC-deadline timer interrupt
# (vector 0x40) out of HLT, prints again, then CLI; HLT (= power off).
        .globl hv_tguest
hv_tguest:
        lea rsi, [rip + tg_m1]
        call tg_puts
        mov ecx, 0x80000000         # CPUID through the VMM filter
        cpuid
        lea rax, [rip + tg_handler]
        mov rdi, 0x9000 + 0x40 * 16
        mov [rdi], ax
        mov word ptr [rdi + 2], 0x10
        mov word ptr [rdi + 4], 0x8E00
        shr rax, 16
        mov [rdi + 6], ax
        shr rax, 16
        mov [rdi + 8], eax
        mov dword ptr [rdi + 12], 0
        lidt [rip + tg_idtr]
        mov ecx, 0x80F              # SVR: enable
        mov eax, 0x1FF
        xor edx, edx
        wrmsr
        mov ecx, 0x832              # LVT timer: TSC-deadline, vector 0x40
        mov eax, 0x40 | (2 << 17)
        wrmsr
        rdtsc
        shl rdx, 32
        or rax, rdx
        add rax, 20000000
        mov rdx, rax
        shr rdx, 32
        mov ecx, 0x6E0
        wrmsr
        sti
1:      hlt
        cmp byte ptr [rip + tg_ticked], 0
        je 1b
        mov eax, 0xFEC00000         # IOAPIC version through the MMIO path
        mov dword ptr [rax], 1
        mov ebx, [rax + 0x10]
        cmp ebx, 0x00170011
        jne 2f
        lea rsi, [rip + tg_m3]
        call tg_puts
2:      lea rsi, [rip + tg_m2]
        call tg_puts
        cli
        hlt
tg_handler:
        mov byte ptr [rip + tg_ticked], 1
        push rax
        push rcx
        push rdx
        mov ecx, 0x80B              # x2APIC EOI
        xor eax, eax
        xor edx, edx
        wrmsr
        pop rdx
        pop rcx
        pop rax
        iretq
tg_puts:
        mov dx, 0x3F8
3:      lodsb
        test al, al
        jz 4f
        out dx, al
        jmp 3b
4:      ret
tg_ticked:
        .byte 0
        .balign 2
tg_idtr:
        .word 0xFFF
        .quad 0x9000
tg_m1:  .asciz "HVTEST guest alive\n"
tg_m3:  .asciz "HVTEST ioapic mmio OK\n"
tg_m2:  .asciz "HVTEST timer irq OK\n"
        .globl hv_end
hv_end:
