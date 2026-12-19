/* The test loader enters the BSP in long mode at 0x100000. The BSP
 * starts the AP in real mode. Both vCPUs share one host CPU in this test. */
.intel_syntax noprefix
.text
.set AP_START, 0xa000          /* above the loader's identity page tables */
.set PHASE, AP_START + 0xf00
.set APIC_ICR, 0x830
.set APIC_TPR, 0x808
.set APIC_SVR, 0x80f
.set APIC_IRR7, 0x827
.set APIC_LVT_TIMER, 0x832
.set APIC_SELF_IPI, 0x83f
.set BSP_DR, 0x10000000
.set AP_DR, 0x20000000

.macro set_debug regs, base
        mov eax, \base
        mov dr0, \regs
        inc eax
        mov dr1, \regs
        inc eax
        mov dr2, \regs
        inc eax
        mov dr3, \regs
        mov eax, 0xffff0ff1        /* set B0 in DR6 */
        mov dr6, \regs
        mov eax, 0x401             /* local execution breakpoint at DR0 */
        mov dr7, \regs
.endm

.macro check_debug regs, base, failed
        mov \regs, dr0
        cmp eax, \base
        jne \failed
        mov \regs, dr1
        cmp eax, \base + 1
        jne \failed
        mov \regs, dr2
        cmp eax, \base + 2
        jne \failed
        mov \regs, dr3
        cmp eax, \base + 3
        jne \failed
        mov \regs, dr6
        test eax, 1
        jz \failed
        mov \regs, dr7
        test eax, 1
        jz \failed
.endm

.code64
.globl _start
_start:
        cli
        cld
        lea rsi, [rip+ap_start]
        mov edi, AP_START
        mov ecx, ap_end - ap_start
        rep movsb
        mov byte ptr [PHASE], 0
        set_debug rax, BSP_DR
        call start_ap
        mov r8b, 1
        call wait_phase
        check_debug rax, BSP_DR, fail
        mov byte ptr [PHASE], 2
        mov r8b, 3
        call wait_phase
        check_debug rax, BSP_DR, fail
        /* Restart with breakpoints armed and an interrupt pending. */
        call start_ap
        mov r8b, 4
        call wait_phase
        check_debug rax, BSP_DR, fail
        lea rsi, [rip+pass_msg]
        call serial
        jmp stop
fail:
        lea rsi, [rip+fail_msg]
        call serial
        mov al, byte ptr [PHASE]
        and al, 0xf
        cmp al, 10
        jb 1f
        add al, 'a' - '0' - 10
1:      add al, '0'
        out dx, al
        mov al, 10
        out dx, al
stop:   hlt
        jmp stop

serial:
        mov dx, 0x3f8
1:      lodsb
        test al, al
        jz 2f
        out dx, al
        jmp 1b
2:      ret

start_ap:
        mov ecx, APIC_ICR
        mov edx, 1
        mov eax, 0x4500            /* INIT level assert */
        wrmsr
        mov eax, 0x4600 | (AP_START >> 12)
        wrmsr
        ret

wait_phase:
        mov r10, 8000000000
        rdtsc
        shl rdx, 32
        or rdx, rax
        mov r9, rdx
1:      cmp byte ptr [PHASE], r8b
        je 2f
        test byte ptr [PHASE], 0x80
        jnz fail
        pause
        rdtsc
        shl rdx, 32
        or rdx, rax
        sub rdx, r9
        cmp rdx, r10
        jb 1b
        jmp fail
2:      ret

pass_msg: .asciz "HV-DEBUG-CONTEXT-OK\n"
fail_msg: .asciz "HV-DEBUG-CONTEXT-FAIL stage="

.code16
ap_start:
        /* INIT/SIPI resets the breakpoint addresses, status and enables. */
        mov cl, 0x85
        mov eax, dr0
        mov ebx, dr1
        or eax, ebx
        mov ebx, dr2
        or eax, ebx
        mov ebx, dr3
        or eax, ebx
        jnz ap_fail
        mov cl, 0x86
        mov eax, dr6
        test eax, 0xf
        jnz ap_fail
        mov cl, 0x87
        mov eax, dr7
        test eax, 0xff
        jnz ap_fail
        cmp byte ptr [PHASE], 3
        je ap_reset
        mov cl, 0x88
        cmp byte ptr [PHASE], 0
        jne ap_fail
        set_debug eax, AP_DR
        mov byte ptr [PHASE], 1
1:      xor eax, eax
        cpuid                      /* next MOV must see the same vCPU context */
        mov cl, 0x89
        check_debug eax, AP_DR, ap_fail
        cmp byte ptr [PHASE], 2
        jne 1b
        /* IF is clear. Queue vector 0xf1 and leave the AP's LVT and
         * priority programmed. Verify the IRQ really reached the IRR. */
        xor edx, edx
        mov ecx, APIC_SVR
        mov eax, 0x1ff
        wrmsr
        mov ecx, APIC_TPR
        mov eax, 0x40
        wrmsr
        mov ecx, APIC_LVT_TIMER
        mov eax, 0x200e0
        wrmsr
        mov ecx, APIC_SELF_IPI
        mov eax, 0xf1
        wrmsr
        mov ecx, APIC_IRR7
        rdmsr
        test eax, 1 << (0xf1 - 224)
        jz ap_lapic_fail
        mov byte ptr [PHASE], 3
1:      pause
        jmp 1b
ap_reset:
        mov ecx, APIC_IRR7
        rdmsr
        test eax, eax
        jnz ap_lapic_fail
        mov ecx, APIC_TPR
        rdmsr
        test eax, eax
        jnz ap_lapic_fail
        mov ecx, APIC_SVR
        rdmsr
        test eax, 0x100
        jnz ap_lapic_fail
        mov ecx, APIC_LVT_TIMER
        rdmsr
        test eax, 0x10000
        jz ap_lapic_fail
        mov byte ptr [PHASE], 4
        jmp ap_stop
ap_lapic_fail:
        mov cl, 0x8a
ap_fail:
        mov byte ptr [PHASE], cl
ap_stop:
        cli
1:      hlt
        jmp 1b
ap_end:
