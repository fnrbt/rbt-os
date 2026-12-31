// AArch64 EL2 hardware hypervisor (nVHE split: EL1 host kernel + thin EL2 world-switcher).
//
// Boot flow:
//   - When entered at EL2 (bare-metal Apple Silicon M1-M3, Pi 5, RK3588, QEMU -M virt,virtualization=on):
//     el2_hv_boot_init installs el2_vectors in VBAR_EL2, enables EL1 AArch64 (HCR_EL2.RW=1),
//     timer access (CNTHCTL_EL2=3), GICv3 system register access (ICC_SRE_EL2 |= 0xF, ICH_HCR_EL2=0),
//     and drops cleanly to EL1 with x22=1.
//   - When entered at EL1 (Apple M1 HVF, QEMU without virtualization=on):
//     el2_hv_boot_init is skipped, el2_hv_active stays 0, and hvEl2Available() returns false.
//   - Secondary CPUs entering smp_secondary at EL2 call el2_hv_secondary_init to install
//     the same EL2 hypervisor stub and per-CPU EL2 stack before dropping to EL1.
//
// Hypercall ABI from host EL1 (TPIDR_EL2 == 0):
//   x0 = 0x48560001 (HVC_HV_PING)        -> x0 = 0x52425432 ("RBT2")
//   x0 = 0x48560002 (HVC_HV_VCPU_RUN)    -> x1 = ctx PA; runs guest EL1/EL0, returns exit_vec in x0
//   x0 = 0x48560003 (HVC_HV_TLBI_S2)     -> x1 = vttbr, x2 = ipa (0 = full VMID flush)
//   x0 = 0x48560004 (HVC_HV_READ_SYSREG) -> x1 = selector (0=MMFR0, 1=ICH_VTR, 2=MIDR, 3=MPIDR, 4=CNTFRQ, 5=CNTVCT)
//   x0 = 0x84xxxxxx / 0xC4xxxxxx         -> host PSCI passthrough via SMC #0

    .equ    HVC_HV_PING,        0x48560001
    .equ    HVC_HV_VCPU_RUN,    0x48560002
    .equ    HVC_HV_TLBI_S2,     0x48560003
    .equ    HVC_HV_READ_SYSREG, 0x48560004
    .equ    HV_PING_MAGIC,      0x52425432  // "RBT2"

    // HvArm64VcpuCtx layout (1 x 4 KiB page, physical address == identity VA)
    // Guest GPRs x0..x30: +0x000..+0x0F7 (x30 at +0x0F0)
    .equ    CTX_G_ELR_EL2,      0x100
    .equ    CTX_G_SPSR_EL2,     0x108
    .equ    CTX_G_SP_EL0,       0x110
    .equ    CTX_G_SP_EL1,       0x118
    .equ    CTX_G_ELR_EL1,      0x120
    .equ    CTX_G_SPSR_EL1,     0x128
    .equ    CTX_G_SCTLR_EL1,    0x130
    .equ    CTX_G_TTBR0_EL1,    0x138
    .equ    CTX_G_TTBR1_EL1,    0x140
    .equ    CTX_G_TCR_EL1,      0x148
    .equ    CTX_G_MAIR_EL1,     0x150
    .equ    CTX_G_AMAIR_EL1,    0x158
    .equ    CTX_G_VBAR_EL1,     0x160
    .equ    CTX_G_CONTEXTIDR,   0x168
    .equ    CTX_G_CPACR_EL1,    0x170
    .equ    CTX_G_TPIDR_EL0,    0x178
    .equ    CTX_G_TPIDR_EL1,    0x180
    .equ    CTX_G_TPIDRRO_EL0,  0x188
    .equ    CTX_G_ESR_EL1,      0x190
    .equ    CTX_G_FAR_EL1,      0x198
    .equ    CTX_G_PAR_EL1,      0x1A0
    .equ    CTX_G_AFSR0_EL1,    0x1A8
    .equ    CTX_G_AFSR1_EL1,    0x1B0
    .equ    CTX_G_CNTKCTL_EL1,  0x1B8
    .equ    CTX_G_CNTV_CTL,     0x1C0
    .equ    CTX_G_CNTV_CVAL,    0x1C8
    .equ    CTX_G_CNTP_CTL,     0x1D0
    .equ    CTX_G_CNTP_CVAL,    0x1D8
    .equ    CTX_G_MDSCR_EL1,    0x1E0
    .equ    CTX_G_CSSELR_EL1,   0x1E8

    // EL2 & Virtual GICv3 control fields (relative to ctx + 0x200, or direct)
    .equ    CTX_EL2_BASE,       0x200
    .equ    CTX_VTTBR_EL2,      0x000
    .equ    CTX_VTCR_EL2,       0x008
    .equ    CTX_HCR_EL2,        0x010
    .equ    CTX_CNTVOFF_EL2,    0x018
    .equ    CTX_VPIDR_EL2,      0x020
    .equ    CTX_VMPIDR_EL2,     0x028
    .equ    CTX_GIC_ENABLED,    0x030
    .equ    CTX_ICH_HCR_EL2,    0x038
    .equ    CTX_ICH_VMCR_EL2,   0x040
    .equ    CTX_ICH_AP1R0_EL2,  0x048
    .equ    CTX_ICH_LR0_EL2,    0x050
    .equ    CTX_ICH_LR1_EL2,    0x058
    .equ    CTX_ICH_LR2_EL2,    0x060
    .equ    CTX_ICH_LR3_EL2,    0x068
    .equ    CTX_ICH_ELRSR_EL2,  0x070
    .equ    CTX_ICH_MISR_EL2,   0x078

    // Exit info written by EL2 on guest exit (relative to ctx + 0x200)
    .equ    CTX_EXIT_VEC,       0x080
    .equ    CTX_ESR_EL2,        0x088
    .equ    CTX_FAR_EL2,        0x090
    .equ    CTX_HPFAR_EL2,      0x098
    .equ    CTX_G_FPCR,         0x0A0
    .equ    CTX_G_FPSR,         0x0A8
    .equ    CTX_G_Q0,           0x300       // 32 x 16 = 512 bytes (0x300..0x4FF)

    // Host EL1 save area inside the same 4 KiB page (relative to CTX_H_BASE = 0x600)
    .equ    CTX_H_BASE,         0x600
    .equ    CTX_H_ELR_EL2,      0x000
    .equ    CTX_H_SPSR_EL2,     0x008
    .equ    CTX_H_SP_EL0,       0x010
    .equ    CTX_H_SP_EL1,       0x018
    .equ    CTX_H_ELR_EL1,      0x020
    .equ    CTX_H_SPSR_EL1,     0x028
    .equ    CTX_H_SCTLR_EL1,    0x030
    .equ    CTX_H_TTBR0_EL1,    0x038
    .equ    CTX_H_TTBR1_EL1,    0x040
    .equ    CTX_H_TCR_EL1,      0x048
    .equ    CTX_H_MAIR_EL1,     0x050
    .equ    CTX_H_AMAIR_EL1,    0x058
    .equ    CTX_H_VBAR_EL1,     0x060
    .equ    CTX_H_CONTEXTIDR,   0x068
    .equ    CTX_H_CPACR_EL1,    0x070
    .equ    CTX_H_TPIDR_EL0,    0x078
    .equ    CTX_H_TPIDR_EL1,    0x080
    .equ    CTX_H_TPIDRRO_EL0,  0x088
    .equ    CTX_H_ESR_EL1,      0x090
    .equ    CTX_H_FAR_EL1,      0x098
    .equ    CTX_H_PAR_EL1,      0x0A0
    .equ    CTX_H_AFSR0_EL1,    0x0A8
    .equ    CTX_H_AFSR1_EL1,    0x0B0
    .equ    CTX_H_CNTKCTL_EL1,  0x0B8
    .equ    CTX_H_MDSCR_EL1,    0x0C0
    .equ    CTX_H_CSSELR_EL1,   0x0C8
    .equ    CTX_H_VPIDR_EL2,    0x0D0
    .equ    CTX_H_VMPIDR_EL2,   0x0D8
    .equ    CTX_H_FPCR,         0x0E0
    .equ    CTX_H_FPSR,         0x0E8
    .equ    CTX_H_Q0,           0x100       // 32 x 16 = 512 bytes (0x700..0x8FF)

    .equ    EL2_MAX_CPUS,       8
    .equ    EL2_STACK_SIZE,     4096

    .macro  el2_lea dst, sym
    adrp    \dst, \sym
    add     \dst, \dst, :lo12:\sym
    .endm

    .macro  save_q0_q31 base, off
    stp     q0,  q1,  [\base, #(\off + 0)]
    stp     q2,  q3,  [\base, #(\off + 32)]
    stp     q4,  q5,  [\base, #(\off + 64)]
    stp     q6,  q7,  [\base, #(\off + 96)]
    stp     q8,  q9,  [\base, #(\off + 128)]
    stp     q10, q11, [\base, #(\off + 160)]
    stp     q12, q13, [\base, #(\off + 192)]
    stp     q14, q15, [\base, #(\off + 224)]
    stp     q16, q17, [\base, #(\off + 256)]
    stp     q18, q19, [\base, #(\off + 288)]
    stp     q20, q21, [\base, #(\off + 320)]
    stp     q22, q23, [\base, #(\off + 352)]
    stp     q24, q25, [\base, #(\off + 384)]
    stp     q26, q27, [\base, #(\off + 416)]
    stp     q28, q29, [\base, #(\off + 448)]
    stp     q30, q31, [\base, #(\off + 480)]
    .endm

    .macro  load_q0_q31 base, off
    ldp     q0,  q1,  [\base, #(\off + 0)]
    ldp     q2,  q3,  [\base, #(\off + 32)]
    ldp     q4,  q5,  [\base, #(\off + 64)]
    ldp     q6,  q7,  [\base, #(\off + 96)]
    ldp     q8,  q9,  [\base, #(\off + 128)]
    ldp     q10, q11, [\base, #(\off + 160)]
    ldp     q12, q13, [\base, #(\off + 192)]
    ldp     q14, q15, [\base, #(\off + 224)]
    ldp     q16, q17, [\base, #(\off + 256)]
    ldp     q18, q19, [\base, #(\off + 288)]
    ldp     q20, q21, [\base, #(\off + 320)]
    ldp     q22, q23, [\base, #(\off + 352)]
    ldp     q24, q25, [\base, #(\off + 384)]
    ldp     q26, q27, [\base, #(\off + 416)]
    ldp     q28, q29, [\base, #(\off + 448)]
    ldp     q30, q31, [\base, #(\off + 480)]
    .endm

    // Configure EL2 baseline state for host EL1 execution (nVHE).
    // Expects SP_EL2 already set; clobbers x9, x10.
    .macro  el2_configure_host
    el2_lea x9, el2_vectors
    msr     vbar_el2, x9
    msr     tpidr_el2, xzr                  // 0 => host EL1 active (not a guest vCPU)
    mov     x9, #(1 << 31)                  // HCR_EL2.RW = 1 (EL1 is AArch64), no host traps
    msr     hcr_el2, x9
    mov     x9, #3                          // CNTHCTL_EL2: EL1PCTEN | EL1PCEN
    msr     cnthctl_el2, x9
    msr     cntvoff_el2, xzr
    movz    x9, #0x33ff                     // CPTR_EL2: RES1 bits set, TFP=0, TCPAC=0
    msr     cptr_el2, x9
    msr     hstr_el2, xzr
    msr     mdcr_el2, xzr
    msr     vttbr_el2, xzr
    msr     vtcr_el2, xzr
    mrs     x9, midr_el1
    msr     vpidr_el2, x9
    mrs     x9, mpidr_el1
    msr     vmpidr_el2, x9
    // Enable GICv3 system register interface for EL1 if hardware implements GICv3 (ID_AA64PFR0.GIC != 0)
    mrs     x9, id_aa64pfr0_el1
    ubfx    x9, x9, #24, #4
    cbz     x9, 99f
    mrs     x9, S3_4_C12_C9_5               // ICC_SRE_EL2
    orr     x9, x9, #0xf                    // SRE | DFB | DIB | Enable
    msr     S3_4_C12_C9_5, x9
    isb
    msr     S3_4_C12_C11_0, xzr             // ICH_HCR_EL2 = 0 (virtual GIC disabled for host)
99:
    // Clean EL1 reset SCTLR_EL1 (MMU off, caches off, little-endian)
    movz    x9, #0x0800
    movk    x9, #0x30d0, lsl #16
    msr     sctlr_el1, x9
    isb
    .endm

    .text

// ============================================================================
// Boot-time EL2 -> EL1 entry (BSP & secondaries)
// ============================================================================

// Called from virt.S at EL2 with x0 = dtb, x30 = EL1 continuation address.
// Preserves x0, sets x22 = 1 to indicate EL2 hypervisor ownership, and ERETs to EL1h.
    .balign 4
    .global el2_hv_boot_init
    .type   el2_hv_boot_init, %function
el2_hv_boot_init:
    msr     spsel, #1
    el2_lea x9, el2_stacks
    add     x9, x9, #EL2_STACK_SIZE         // CPU 0 EL2 stack top
    mov     sp, x9
    el2_configure_host
    mov     x22, #1                         // EL2 active marker carried across .bss clear
    mov     x9, #0x3c5                      // DAIF masked, EL1h
    msr     spsr_el2, x9
    msr     elr_el2, x30
    isb
    eret
    .size   el2_hv_boot_init, . - el2_hv_boot_init

// Called from smp.S at EL2 with x0 = root | slot_index, x30 = EL1 continuation address.
// Preserves x0 and drops cleanly to EL1h with per-CPU EL2 stack & VBAR_EL2 installed.
    .balign 4
    .global el2_hv_secondary_init
    .type   el2_hv_secondary_init, %function
el2_hv_secondary_init:
    msr     spsel, #1
    and     x10, x0, #0xfff                 // slot_index (0..6)
    add     x10, x10, #1                    // CPU 1..7 -> stack index 1..7
    cmp     x10, #EL2_MAX_CPUS
    b.lo    1f
    mov     x10, #(EL2_MAX_CPUS - 1)
1:  add     x10, x10, #1                    // top of stack slot
    el2_lea x9, el2_stacks
    add     x9, x9, x10, lsl #12            // el2_stacks + (slot + 2) * 4096
    mov     sp, x9
    el2_configure_host
    mov     x9, #0x3c5                      // DAIF masked, EL1h
    msr     spsr_el2, x9
    msr     elr_el2, x30
    isb
    eret
    .size   el2_hv_secondary_init, . - el2_hv_secondary_init

// ============================================================================
// EL2 Vector Table (2 KiB aligned)
// ============================================================================

    .balign 2048
    .global el2_vectors
el2_vectors:
    // Current EL with SP0 (0..3)
    .balign 128
    b       el2_fatal
    .balign 128
    b       el2_fatal
    .balign 128
    b       el2_fatal
    .balign 128
    b       el2_fatal

    // Current EL with SPx (4..7)
    .balign 128
    b       el2_fatal
    .balign 128
    b       el2_fatal
    .balign 128
    b       el2_fatal
    .balign 128
    b       el2_fatal

    // Lower EL using AArch64 (8..11): Host EL1 HVCs OR Guest EL1/EL0 exits!
    .balign 128
    b       el2_sync_lower64
    .balign 128
    b       el2_irq_lower64
    .balign 128
    b       el2_fiq_lower64
    .balign 128
    b       el2_serr_lower64

    // Lower EL using AArch32 (12..15)
    .balign 128
    b       el2_fatal
    .balign 128
    b       el2_fatal
    .balign 128
    b       el2_fatal
    .balign 128
    b       el2_fatal
    .balign 128

el2_fatal:
    wfe
    b       el2_fatal

// ============================================================================
// Lower-EL64 Vector Entries (Host HVC vs Guest Exit dispatch via TPIDR_EL2)
// ============================================================================

el2_sync_lower64:
    stp     x0, x1, [sp, #-16]!
    mrs     x0, tpidr_el2
    cbz     x0, el2_host_hvc                // TPIDR_EL2 == 0 => Host EL1 hypercall!
    mov     x1, #0                          // exit_vec = 0 (Sync)
    b       el2_guest_exit

el2_irq_lower64:
    stp     x0, x1, [sp, #-16]!
    mrs     x0, tpidr_el2
    cbz     x0, el2_fatal
    mov     x1, #1                          // exit_vec = 1 (IRQ)
    b       el2_guest_exit

el2_fiq_lower64:
    stp     x0, x1, [sp, #-16]!
    mrs     x0, tpidr_el2
    cbz     x0, el2_fatal
    mov     x1, #2                          // exit_vec = 2 (FIQ)
    b       el2_guest_exit

el2_serr_lower64:
    stp     x0, x1, [sp, #-16]!
    mrs     x0, tpidr_el2
    cbz     x0, el2_fatal
    mov     x1, #3                          // exit_vec = 3 (SError)
    b       el2_guest_exit

// ============================================================================
// Host EL1 Hypercall Dispatcher (TPIDR_EL2 == 0)
// ============================================================================

el2_host_hvc:
    ldp     x0, x1, [sp], #16               // restore host x0, x1

    // 1. HVC_HV_PING (0x48560001)
    movz    x9, #0x0001
    movk    x9, #0x4856, lsl #16
    cmp     x0, x9
    b.ne    .Lchk_run
    movz    x0, #0x5432
    movk    x0, #0x5242, lsl #16            // "RBT2"
    eret

.Lchk_run:
    // 2. HVC_HV_VCPU_RUN (0x48560002), x1 = ctx PA
    movz    x9, #0x0002
    movk    x9, #0x4856, lsl #16
    cmp     x0, x9
    b.eq    el2_vcpu_enter

    // 3. HVC_HV_TLBI_S2 (0x48560003), x1 = vttbr, x2 = ipa (0 = full VMID flush)
    movz    x9, #0x0003
    movk    x9, #0x4856, lsl #16
    cmp     x0, x9
    b.ne    .Lchk_sysreg
    msr     vttbr_el2, x1
    isb
    cbz     x2, .Ltlbi_all
    lsr     x9, x2, #12
    tlbi    ipas2e1is, x9
    dsb     ish
    tlbi    vmalle1is
    dsb     ish
    b       .Ltlbi_done
.Ltlbi_all:
    tlbi    vmalls12e1is
    dsb     ish
.Ltlbi_done:
    msr     vttbr_el2, xzr
    isb
    mov     x0, xzr
    eret

.Lchk_sysreg:
    // 4. HVC_HV_READ_SYSREG (0x48560004), x1 = selector
    movz    x9, #0x0004
    movk    x9, #0x4856, lsl #16
    cmp     x0, x9
    b.ne    .Lchk_psci
    cmp     x1, #0
    b.ne    1f
    mrs     x0, id_aa64mmfr0_el1
    eret
1:  cmp     x1, #1
    b.ne    2f
    mrs     x9, id_aa64pfr0_el1
    ubfx    x9, x9, #24, #4
    cbz     x9, .Lret_zero
    mrs     x0, S3_4_C12_C11_1              // ICH_VTR_EL2
    eret
2:  cmp     x1, #2
    b.ne    3f
    mrs     x0, midr_el1
    eret
3:  cmp     x1, #3
    b.ne    4f
    mrs     x0, mpidr_el1
    eret
4:  cmp     x1, #4
    b.ne    5f
    mrs     x0, cntfrq_el0
    eret
5:  cmp     x1, #5
    b.ne    .Lret_zero
    isb
    mrs     x0, cntvct_el0
    eret
.Lret_zero:
    mov     x0, xzr
    eret

.Lchk_psci:
    // 5. Host PSCI forwarding (0x84xxxxxx or 0xC4xxxxxx) -> SMC #0 to QEMU/EL3 PSCI
    movz    x10, #0xbf00, lsl #16
    and     x9, x0, x10
    movz    x10, #0x8400, lsl #16
    cmp     x9, x10
    b.ne    .Lunknown_hvc
    smc     #0
    eret

.Lunknown_hvc:
    mov     x0, #-1
    eret

// ============================================================================
// Guest World Switch: Host EL1 -> EL2 -> Guest EL1/EL0 -> EL2 -> Host EL1
// ============================================================================

// Entry: x1 = ctx PA (HvArm64VcpuCtx, 4 KiB page).
el2_vcpu_enter:
    cbz     x1, .Lunknown_hvc
    mov     x0, x1                          // x0 = ctx PA
    add     x13, x0, #CTX_H_BASE            // x13 = host save area (+0x600)

    // --- Save host EL2 return state & EL1 sysregs into [x13 + CTX_H_*] ---
    mrs     x9, elr_el2
    mrs     x10, spsr_el2
    stp     x9, x10, [x13, #CTX_H_ELR_EL2]
    mrs     x9, sp_el0
    mrs     x10, sp_el1
    stp     x9, x10, [x13, #CTX_H_SP_EL0]
    mrs     x9, elr_el1
    mrs     x10, spsr_el1
    stp     x9, x10, [x13, #CTX_H_ELR_EL1]
    mrs     x9, sctlr_el1
    mrs     x10, ttbr0_el1
    stp     x9, x10, [x13, #CTX_H_SCTLR_EL1]
    mrs     x9, ttbr1_el1
    mrs     x10, tcr_el1
    stp     x9, x10, [x13, #CTX_H_TTBR1_EL1]
    mrs     x9, mair_el1
    mrs     x10, amair_el1
    stp     x9, x10, [x13, #CTX_H_MAIR_EL1]
    mrs     x9, vbar_el1
    mrs     x10, contextidr_el1
    stp     x9, x10, [x13, #CTX_H_VBAR_EL1]
    mrs     x9, cpacr_el1
    mrs     x10, tpidr_el0
    stp     x9, x10, [x13, #CTX_H_CPACR_EL1]
    mrs     x9, tpidr_el1
    mrs     x10, tpidrro_el0
    stp     x9, x10, [x13, #CTX_H_TPIDR_EL1]
    mrs     x9, esr_el1
    mrs     x10, far_el1
    stp     x9, x10, [x13, #CTX_H_ESR_EL1]
    mrs     x9, par_el1
    mrs     x10, afsr0_el1
    stp     x9, x10, [x13, #CTX_H_PAR_EL1]
    mrs     x9, afsr1_el1
    mrs     x10, cntkctl_el1
    stp     x9, x10, [x13, #CTX_H_AFSR1_EL1]
    mrs     x9, mdscr_el1
    mrs     x10, csselr_el1
    stp     x9, x10, [x13, #CTX_H_MDSCR_EL1]
    mrs     x9, vpidr_el2
    mrs     x10, vmpidr_el2
    stp     x9, x10, [x13, #CTX_H_VPIDR_EL2]
    mrs     x9, fpcr
    mrs     x10, fpsr
    stp     x9, x10, [x13, #CTX_H_FPCR]
    save_q0_q31 x13, CTX_H_Q0

    // --- Load Stage-2 MMU, HCR_EL2, Virtual Timer offset, VPIDR/VMPIDR ---
    add     x14, x0, #CTX_EL2_BASE          // x14 = ctx + 0x200
    ldp     x9, x10, [x14, #CTX_VTTBR_EL2]
    msr     vttbr_el2, x9
    msr     vtcr_el2, x10
    ldp     x9, x10, [x14, #CTX_HCR_EL2]
    msr     hcr_el2, x9
    msr     cntvoff_el2, x10
    ldp     x9, x10, [x14, #CTX_VPIDR_EL2]
    cbz     x9, 1f
    msr     vpidr_el2, x9
1:  msr     vmpidr_el2, x10

    // --- Load Virtual GICv3 state (ICH_HCR, VMCR, AP1R0, LR0..LR3) if enabled ---
    ldr     x9, [x14, #CTX_GIC_ENABLED]
    cbz     x9, .Lskip_gic_load
    ldp     x9, x10, [x14, #CTX_ICH_HCR_EL2]
    msr     S3_4_C12_C11_7, x10             // ICH_VMCR_EL2
    ldr     x11, [x14, #CTX_ICH_AP1R0_EL2]
    msr     S3_4_C12_C9_0, x11              // ICH_AP1R0_EL2
    ldp     x11, x12, [x14, #CTX_ICH_LR0_EL2]
    msr     S3_4_C12_C12_0, x11             // ICH_LR0_EL2
    msr     S3_4_C12_C12_1, x12             // ICH_LR1_EL2
    ldp     x11, x12, [x14, #CTX_ICH_LR2_EL2]
    msr     S3_4_C12_C12_2, x11             // ICH_LR2_EL2
    msr     S3_4_C12_C12_3, x12             // ICH_LR3_EL2
    msr     S3_4_C12_C11_0, x9              // ICH_HCR_EL2 (enable last)
.Lskip_gic_load:

    // --- Load guest EL1 system registers & FP/NEON ---
    ldp     x9, x10, [x0, #CTX_G_SP_EL0]
    msr     sp_el0, x9
    msr     sp_el1, x10
    ldp     x9, x10, [x0, #CTX_G_ELR_EL1]
    msr     elr_el1, x9
    msr     spsr_el1, x10
    ldp     x9, x10, [x0, #CTX_G_SCTLR_EL1]
    msr     sctlr_el1, x9
    msr     ttbr0_el1, x10
    ldp     x9, x10, [x0, #CTX_G_TTBR1_EL1]
    msr     ttbr1_el1, x9
    msr     tcr_el1, x10
    ldp     x9, x10, [x0, #CTX_G_MAIR_EL1]
    msr     mair_el1, x9
    msr     amair_el1, x10
    ldp     x9, x10, [x0, #CTX_G_VBAR_EL1]
    msr     vbar_el1, x9
    msr     contextidr_el1, x10
    ldp     x9, x10, [x0, #CTX_G_CPACR_EL1]
    msr     cpacr_el1, x9
    msr     tpidr_el0, x10
    ldp     x9, x10, [x0, #CTX_G_TPIDR_EL1]
    msr     tpidr_el1, x9
    msr     tpidrro_el0, x10
    ldp     x9, x10, [x0, #CTX_G_ESR_EL1]
    msr     esr_el1, x9
    msr     far_el1, x10
    ldp     x9, x10, [x0, #CTX_G_PAR_EL1]
    msr     par_el1, x9
    msr     afsr0_el1, x10
    ldp     x9, x10, [x0, #CTX_G_AFSR1_EL1]
    msr     afsr1_el1, x9
    msr     cntkctl_el1, x10
    ldp     x9, x10, [x0, #CTX_G_CNTV_CTL]
    msr     cntv_cval_el0, x10
    msr     cntv_ctl_el0, x9
    ldp     x9, x10, [x0, #CTX_G_MDSCR_EL1]
    msr     mdscr_el1, x9
    msr     csselr_el1, x10

    ldp     x9, x10, [x14, #CTX_G_FPCR]
    msr     fpcr, x9
    msr     fpsr, x10
    add     x13, x0, #CTX_G_Q0
    load_q0_q31 x13, 0

    // --- Load guest PC (ELR_EL2) and PSTATE (SPSR_EL2), mark guest active in TPIDR_EL2 ---
    ldp     x9, x10, [x0, #CTX_G_ELR_EL2]
    msr     elr_el2, x9
    msr     spsr_el2, x10
    msr     tpidr_el2, x0
    isb

    // --- Load guest GPRs x0..x30 and ERET into guest ---
    ldp     x2,  x3,  [x0, #16]
    ldp     x4,  x5,  [x0, #32]
    ldp     x6,  x7,  [x0, #48]
    ldp     x8,  x9,  [x0, #64]
    ldp     x10, x11, [x0, #80]
    ldp     x12, x13, [x0, #96]
    ldp     x14, x15, [x0, #112]
    ldp     x16, x17, [x0, #128]
    ldp     x18, x19, [x0, #144]
    ldp     x20, x21, [x0, #160]
    ldp     x22, x23, [x0, #176]
    ldp     x24, x25, [x0, #192]
    ldp     x26, x27, [x0, #208]
    ldp     x28, x29, [x0, #224]
    ldr     x30, [x0, #240]
    ldp     x0,  x1,  [x0, #0]
    eret

// ============================================================================
// Guest Exit Path: x0 = ctx PA, x1 = exit_vec (0..3), original guest x0/x1 on [sp]
// ============================================================================

el2_guest_exit:
    // Save guest x2..x30, then pop and save original guest x0..x1
    stp     x2,  x3,  [x0, #16]
    stp     x4,  x5,  [x0, #32]
    stp     x6,  x7,  [x0, #48]
    stp     x8,  x9,  [x0, #64]
    stp     x10, x11, [x0, #80]
    stp     x12, x13, [x0, #96]
    stp     x14, x15, [x0, #112]
    stp     x16, x17, [x0, #128]
    stp     x18, x19, [x0, #144]
    stp     x20, x21, [x0, #160]
    stp     x22, x23, [x0, #176]
    stp     x24, x25, [x0, #192]
    stp     x26, x27, [x0, #208]
    stp     x28, x29, [x0, #224]
    str     x30, [x0, #240]
    ldp     x2,  x3,  [sp], #16
    stp     x2,  x3,  [x0, #0]

    // Clear TPIDR_EL2 immediately so we are back in host-owned EL2 mode
    msr     tpidr_el2, xzr
    add     x14, x0, #CTX_EL2_BASE          // x14 = ctx + 0x200

    // Save exit metadata: exit_vec, ESR_EL2, FAR_EL2, HPFAR_EL2, ELR_EL2, SPSR_EL2
    mrs     x9, esr_el2
    stp     x1, x9, [x14, #CTX_EXIT_VEC]
    mrs     x9, far_el2
    mrs     x10, hpfar_el2
    stp     x9, x10, [x14, #CTX_FAR_EL2]
    mrs     x9, elr_el2
    mrs     x10, spsr_el2
    stp     x9, x10, [x0, #CTX_G_ELR_EL2]

    // Save guest FP/NEON
    add     x13, x0, #CTX_G_Q0
    save_q0_q31 x13, 0
    mrs     x9, fpcr
    mrs     x10, fpsr
    stp     x9, x10, [x14, #CTX_G_FPCR]

    // Save guest EL1 system registers
    mrs     x9, sp_el0
    mrs     x10, sp_el1
    stp     x9, x10, [x0, #CTX_G_SP_EL0]
    mrs     x9, elr_el1
    mrs     x10, spsr_el1
    stp     x9, x10, [x0, #CTX_G_ELR_EL1]
    mrs     x9, sctlr_el1
    mrs     x10, ttbr0_el1
    stp     x9, x10, [x0, #CTX_G_SCTLR_EL1]
    mrs     x9, ttbr1_el1
    mrs     x10, tcr_el1
    stp     x9, x10, [x0, #CTX_G_TTBR1_EL1]
    mrs     x9, mair_el1
    mrs     x10, amair_el1
    stp     x9, x10, [x0, #CTX_G_MAIR_EL1]
    mrs     x9, vbar_el1
    mrs     x10, contextidr_el1
    stp     x9, x10, [x0, #CTX_G_VBAR_EL1]
    mrs     x9, cpacr_el1
    mrs     x10, tpidr_el0
    stp     x9, x10, [x0, #CTX_G_CPACR_EL1]
    mrs     x9, tpidr_el1
    mrs     x10, tpidrro_el0
    stp     x9, x10, [x0, #CTX_G_TPIDR_EL1]
    mrs     x9, esr_el1
    mrs     x10, far_el1
    stp     x9, x10, [x0, #CTX_G_ESR_EL1]
    mrs     x9, par_el1
    mrs     x10, afsr0_el1
    stp     x9, x10, [x0, #CTX_G_PAR_EL1]
    mrs     x9, afsr1_el1
    mrs     x10, cntkctl_el1
    stp     x9, x10, [x0, #CTX_G_AFSR1_EL1]
    mrs     x9, cntv_ctl_el0
    mrs     x10, cntv_cval_el0
    stp     x9, x10, [x0, #CTX_G_CNTV_CTL]
    msr     cntv_ctl_el0, xzr               // silence guest virtual timer while host runs
    mrs     x9, mdscr_el1
    mrs     x10, csselr_el1
    stp     x9, x10, [x0, #CTX_G_MDSCR_EL1]

    // Save Virtual GICv3 state and disable virtual CPU interface for host
    ldr     x9, [x14, #CTX_GIC_ENABLED]
    cbz     x9, .Lskip_gic_save
    mrs     x9, S3_4_C12_C11_0              // ICH_HCR_EL2
    mrs     x10, S3_4_C12_C11_7             // ICH_VMCR_EL2
    stp     x9, x10, [x14, #CTX_ICH_HCR_EL2]
    mrs     x9, S3_4_C12_C9_0               // ICH_AP1R0_EL2
    str     x9, [x14, #CTX_ICH_AP1R0_EL2]
    mrs     x9, S3_4_C12_C12_0              // ICH_LR0_EL2
    mrs     x10, S3_4_C12_C12_1             // ICH_LR1_EL2
    stp     x9, x10, [x14, #CTX_ICH_LR0_EL2]
    mrs     x9, S3_4_C12_C12_2              // ICH_LR2_EL2
    mrs     x10, S3_4_C12_C12_3             // ICH_LR3_EL2
    stp     x9, x10, [x14, #CTX_ICH_LR2_EL2]
    mrs     x9, S3_4_C12_C11_5              // ICH_ELRSR_EL2
    mrs     x10, S3_4_C12_C11_2             // ICH_MISR_EL2
    stp     x9, x10, [x14, #CTX_ICH_ELRSR_EL2]
    msr     S3_4_C12_C11_0, xzr             // ICH_HCR_EL2 = 0
.Lskip_gic_save:

    // Disable Stage-2 translation & traps for host EL1
    mov     x9, #(1 << 31)                  // HCR_EL2.RW = 1
    msr     hcr_el2, x9
    msr     vttbr_el2, xzr
    msr     cntvoff_el2, xzr
    isb

    // --- Restore host EL1 system registers & FP/NEON ---
    add     x13, x0, #CTX_H_BASE            // x13 = host save area (+0x600)
    ldp     x9, x10, [x13, #CTX_H_VPIDR_EL2]
    msr     vpidr_el2, x9
    msr     vmpidr_el2, x10
    ldp     x9, x10, [x13, #CTX_H_SP_EL0]
    msr     sp_el0, x9
    msr     sp_el1, x10
    ldp     x9, x10, [x13, #CTX_H_ELR_EL1]
    msr     elr_el1, x9
    msr     spsr_el1, x10
    ldp     x9, x10, [x13, #CTX_H_TTBR1_EL1]
    msr     ttbr1_el1, x9
    msr     tcr_el1, x10
    ldp     x9, x10, [x13, #CTX_H_MAIR_EL1]
    msr     mair_el1, x9
    msr     amair_el1, x10
    ldp     x9, x10, [x13, #CTX_H_VBAR_EL1]
    msr     vbar_el1, x9
    msr     contextidr_el1, x10
    ldp     x9, x10, [x13, #CTX_H_CPACR_EL1]
    msr     cpacr_el1, x9
    msr     tpidr_el0, x10
    ldp     x9, x10, [x13, #CTX_H_TPIDR_EL1]
    msr     tpidr_el1, x9
    msr     tpidrro_el0, x10
    ldp     x9, x10, [x13, #CTX_H_ESR_EL1]
    msr     esr_el1, x9
    msr     far_el1, x10
    ldp     x9, x10, [x13, #CTX_H_PAR_EL1]
    msr     par_el1, x9
    msr     afsr0_el1, x10
    ldp     x9, x10, [x13, #CTX_H_AFSR1_EL1]
    msr     afsr1_el1, x9
    msr     cntkctl_el1, x10
    ldp     x9, x10, [x13, #CTX_H_MDSCR_EL1]
    msr     mdscr_el1, x9
    msr     csselr_el1, x10
    ldp     x9, x10, [x13, #CTX_H_SCTLR_EL1]
    msr     ttbr0_el1, x10
    msr     sctlr_el1, x9
    isb
    tlbi    vmalle1
    dsb     nsh
    isb

    ldp     x9, x10, [x13, #CTX_H_FPCR]
    msr     fpcr, x9
    msr     fpsr, x10
    load_q0_q31 x13, CTX_H_Q0

    // Return exit_vec in x0 to host EL1 (arm_hv_vcpu_run)
    ldp     x9, x10, [x13, #CTX_H_ELR_EL2]
    msr     elr_el2, x9
    msr     spsr_el2, x10
    mov     x0, x1
    dsb     sy
    isb
    eret

// ============================================================================
// EL1-Callable HAL Primitives (wired into virt.S arm_hal_ops slots 35..41)
// ============================================================================

    .balign 4
    .global arm_hv_el2_available
    .type   arm_hv_el2_available, %function
arm_hv_el2_available:
    el2_lea x9, el2_hv_active
    ldr     x0, [x9]
    ret
    .size   arm_hv_el2_available, . - arm_hv_el2_available

    .balign 4
    .global arm_hv_ping
    .type   arm_hv_ping, %function
arm_hv_ping:
    el2_lea x9, el2_hv_active
    ldr     x9, [x9]
    cbz     x9, 1f
    movz    x0, #0x0001
    movk    x0, #0x4856, lsl #16
    hvc     #0
    ret
1:  mov     x0, xzr
    ret
    .size   arm_hv_ping, . - arm_hv_ping

// arm_hv_vcpu_run(x0 = ctx PA) -> x0 = exit_vec (0=Sync, 1=IRQ, 2=FIQ, 3=SError, -1=unavailable)
    .balign 4
    .global arm_hv_vcpu_run
    .type   arm_hv_vcpu_run, %function
arm_hv_vcpu_run:
    stp     x29, x30, [sp, #-176]!
    mov     x29, sp
    stp     x18, x19, [sp, #16]
    stp     x20, x21, [sp, #32]
    stp     x22, x23, [sp, #48]
    stp     x24, x25, [sp, #64]
    stp     x26, x27, [sp, #80]
    str     x28, [sp, #96]
    stp     d8,  d9,  [sp, #112]
    stp     d10, d11, [sp, #128]
    stp     d12, d13, [sp, #144]
    stp     d14, d15, [sp, #160]

    el2_lea x9, el2_hv_active
    ldr     x9, [x9]
    cbz     x9, .Lrun_unavail

    mov     x19, x0                         // save ctx PA

    // Clean+invalidate ctx page so uncached EL2 sees host writes cleanly on bare metal
    mov     x0, x19
    mov     x1, #4096
    bl      arm_dcache_clean_inval

    mov     x1, x19
    movz    x0, #0x0002
    movk    x0, #0x4856, lsl #16
    hvc     #0
    mov     x20, x0                         // save exit_vec

    // Invalidate ctx page so cached EL1 reads EL2's uncached writes cleanly on bare metal
    mov     x0, x19
    mov     x1, #4096
    bl      arm_dcache_inval

    mov     x0, x20
    b       .Lrun_ret

.Lrun_unavail:
    mov     x0, #-1
.Lrun_ret:
    ldp     d14, d15, [sp, #160]
    ldp     d12, d13, [sp, #144]
    ldp     d10, d11, [sp, #128]
    ldp     d8,  d9,  [sp, #112]
    ldr     x28, [sp, #96]
    ldp     x26, x27, [sp, #80]
    ldp     x24, x25, [sp, #64]
    ldp     x22, x23, [sp, #48]
    ldp     x20, x21, [sp, #32]
    ldp     x18, x19, [sp, #16]
    ldp     x29, x30, [sp], #176
    ret
    .size   arm_hv_vcpu_run, . - arm_hv_vcpu_run

// arm_hv_tlbi_s2(x0 = vttbr, x1 = ipa) -> 0
    .balign 4
    .global arm_hv_tlbi_s2
    .type   arm_hv_tlbi_s2, %function
arm_hv_tlbi_s2:
    el2_lea x9, el2_hv_active
    ldr     x9, [x9]
    cbz     x9, 1f
    mov     x2, x1
    mov     x1, x0
    movz    x0, #0x0003
    movk    x0, #0x4856, lsl #16
    hvc     #0
    ret
1:  mov     x0, xzr
    ret
    .size   arm_hv_tlbi_s2, . - arm_hv_tlbi_s2

// arm_hv_read_sysreg(x0 = selector) -> val
    .balign 4
    .global arm_hv_read_sysreg
    .type   arm_hv_read_sysreg, %function
arm_hv_read_sysreg:
    el2_lea x9, el2_hv_active
    ldr     x9, [x9]
    cbz     x9, 1f
    mov     x1, x0
    movz    x0, #0x0004
    movk    x0, #0x4856, lsl #16
    hvc     #0
    ret
1:  mov     x0, xzr
    ret
    .size   arm_hv_read_sysreg, . - arm_hv_read_sysreg

// arm_hv_dcache_clean_range(x0 = start, x1 = size) -> 0
    .balign 4
    .global arm_hv_dcache_clean_range
    .type   arm_hv_dcache_clean_range, %function
arm_hv_dcache_clean_range:
    stp     x29, x30, [sp, #-16]!
    mov     x29, sp
    bl      arm_dcache_clean_inval
    mov     x0, xzr
    ldp     x29, x30, [sp], #16
    ret
    .size   arm_hv_dcache_clean_range, . - arm_hv_dcache_clean_range

// arm_hv_dcache_inval_range(x0 = start, x1 = size) -> 0
    .balign 4
    .global arm_hv_dcache_inval_range
    .type   arm_hv_dcache_inval_range, %function
arm_hv_dcache_inval_range:
    stp     x29, x30, [sp, #-16]!
    mov     x29, sp
    bl      arm_dcache_inval
    mov     x0, xzr
    ldp     x29, x30, [sp], #16
    ret
    .size   arm_hv_dcache_inval_range, . - arm_hv_dcache_inval_range

// ============================================================================
// EL2 BSS State (zeroed on boot, el2_hv_active populated right after .bss clear)
// ============================================================================

    .bss
    .balign 8
    .global el2_hv_active
el2_hv_active:
    .quad   0
    .balign 4096
el2_stacks:
    .space  EL2_MAX_CPUS * EL2_STACK_SIZE
