// arm64 exception vectors, GICv3 CPU interface and switch between two EL0 tasks, on timer or system call.
// Machine mechanics only: F# owns GIC MMIO (arm_gic_init), scheduling and checks (arm_irq_tick),
// system calls, their rescheduling and faults (arm_user_sync) and fault reporting (arm_exception).
// arm_user_switch installs an address space. EL1 always runs with IRQs masked.

    // arm_boot_info
    .equ    BOOT_UART, 8
    .equ    BOOT_STATE, 0x200

    // The rest of arm_boot_info, relative to BOOT_STATE like the state below
    .equ    BOOT_TTBR0, 0x100 - BOOT_STATE
    .equ    USER_TTBR0, 0x180 - BOOT_STATE      // one per task
    .equ    USER_PRIVATE, 0x190 - BOOT_STATE    // one per task
    .equ    USER_CLIENT_ARG, 0x1b0 - BOOT_STATE // uint32, initial x7 of task 0 (the client)

    // Interrupt state, relative to arm_boot_info + BOOT_STATE
    .equ    STATE_QUANTUM, 40
    .equ    STATE_CURRENT, 48
    .equ    STATE_FRAME0, 56            // one per task
    .equ    STATE_BOOT_SP, 72
    .equ    STATE_RESULT, 80
    .equ    STATE_USER_LABELS, 216
    .equ    STATE_PAGE_REQUESTED, 0x518 - BOOT_STATE    // user page change, pending while these differ
    .equ    STATE_PAGE_COMMITTED, 0x520 - BOOT_STATE

    // Interrupted-context frame; x0-x30 start at 0. F# reads this layout.
    .equ    FRAME_X20, 160
    .equ    FRAME_X30, 240              // x30, ELR
    .equ    FRAME_ELR, 248              // ELR, SPSR
    .equ    FRAME_SPSR, 256             // SPSR, FPCR
    .equ    FRAME_FPSR, 272             // FPSR, SP_EL0
    .equ    FRAME_SP_EL0, 280
    .equ    FRAME_Q0, 288
    .equ    FRAME_Q31, 784
    .equ    FRAME_TPIDR, 800
    .equ    FRAME_TTBR0, 808            // checked by F#, never restored from here
    .equ    FRAME_BYTES, 816

    // User address space
    .equ    USER_TEXT, 0x4000000000
    .equ    USER_DATA, 0x11000          // these are relative to USER_TEXT
    .equ    USER_GUARD, 0x12000
    .equ    USER_STACK_TOP, 0x17000

    .equ    USER_SPSR, 0x340            // EL0t, D/A/F masked, I unmasked (GIC)
    .equ    USER_SPSR_FIQ, 0x300        // EL0t, D/A masked, I & F unmasked (Apple AIC FIQ)
    .equ    IRQ_CUR_SPX, 5              // EL1 IRQ using SP_EL1
    .equ    SYNC_LOWER_A64, 8           // vector indexes
    .equ    IRQ_LOWER_A64, 9
    .equ    FIQ_LOWER_A64, 10
    .equ    BOOT_IRQ_KIND, 0xd10        // ArmFdtRanges.IrqAppleAic = 3
    .equ    BOOT_EL1_IRQ_STATE, 0xea0   // EL1 IRQ state page ptr

    .macro  address reg, symbol
    adrp    \reg, \symbol
    add     \reg, \reg, :lo12:\symbol
    .endm

    // Enables FP/SIMD at EL1 and EL0, leaving the previous CPACR_EL1 in \previous. Clobbers x9.
    .macro  enable_fp previous
    mrs     \previous, cpacr_el1
    orr     x9, \previous, #(3 << 20)
    msr     cpacr_el1, x9
    isb
    .endm

    // \op is stp or ldp; sp is the frame.
    .macro  frame_x0_x29 op
    \op     x0, x1, [sp, #0]
    \op     x2, x3, [sp, #16]
    \op     x4, x5, [sp, #32]
    \op     x6, x7, [sp, #48]
    \op     x8, x9, [sp, #64]
    \op     x10, x11, [sp, #80]
    \op     x12, x13, [sp, #96]
    \op     x14, x15, [sp, #112]
    \op     x16, x17, [sp, #128]
    \op     x18, x19, [sp, #144]
    \op     x20, x21, [sp, #160]
    \op     x22, x23, [sp, #176]
    \op     x24, x25, [sp, #192]
    \op     x26, x27, [sp, #208]
    \op     x28, x29, [sp, #224]
    .endm

    .macro  frame_q0_q31 op
    \op     q0, q1, [sp, #(FRAME_Q0 + 0)]
    \op     q2, q3, [sp, #(FRAME_Q0 + 32)]
    \op     q4, q5, [sp, #(FRAME_Q0 + 64)]
    \op     q6, q7, [sp, #(FRAME_Q0 + 96)]
    \op     q8, q9, [sp, #(FRAME_Q0 + 128)]
    \op     q10, q11, [sp, #(FRAME_Q0 + 160)]
    \op     q12, q13, [sp, #(FRAME_Q0 + 192)]
    \op     q14, q15, [sp, #(FRAME_Q0 + 224)]
    \op     q16, q17, [sp, #(FRAME_Q0 + 256)]
    \op     q18, q19, [sp, #(FRAME_Q0 + 288)]
    \op     q20, q21, [sp, #(FRAME_Q0 + 320)]
    \op     q22, q23, [sp, #(FRAME_Q0 + 352)]
    \op     q24, q25, [sp, #(FRAME_Q0 + 384)]
    \op     q26, q27, [sp, #(FRAME_Q0 + 416)]
    \op     q28, q29, [sp, #(FRAME_Q0 + 448)]
    \op     q30, q31, [sp, #(FRAME_Q0 + 480)]
    .endm

    // Saves the whole EL0 context at the top of the task's kernel stack.
    .macro  save_user
    sub     sp, sp, #FRAME_BYTES
    frame_x0_x29 stp
    mrs     x9, elr_el1
    mrs     x10, spsr_el1
    mrs     x11, fpcr
    mrs     x12, fpsr
    mrs     x13, sp_el0
    mrs     x14, tpidr_el0
    mrs     x15, ttbr0_el1
    stp     x30, x9, [sp, #FRAME_X30]
    stp     x10, x11, [sp, #FRAME_SPSR]
    stp     x12, x13, [sp, #FRAME_FPSR]
    str     x14, [sp, #FRAME_TPIDR]
    str     x15, [sp, #FRAME_TTBR0]
    frame_q0_q31 stp
    .endm

    // Callee-saved registers in the bootstrap frame of arm_interrupt, above x29/x30.
    .macro  boot_x19_x28 op
    \op     x19, x20, [sp, #16]
    \op     x21, x22, [sp, #32]
    \op     x23, x24, [sp, #48]
    \op     x25, x26, [sp, #64]
    \op     x27, x28, [sp, #80]
    .endm

    .macro  boot_d8_d15 op
    \op     d8, d9, [sp, #96]
    \op     d10, d11, [sp, #112]
    \op     d12, d13, [sp, #128]
    \op     d14, d15, [sp, #144]
    .endm

    // Builds the first frame of task \index at the top of its kernel stack. x19 = state.
    .macro  init_task top, index
    address x9, \top
    sub     x10, x9, #FRAME_BYTES
    mov     x11, x10
1:  stp     xzr, xzr, [x11], #16
    cmp     x11, x9
    b.lo    1b
    mov     x12, #(\index + 1)
    mov     x13, #USER_TEXT
    add     x14, x13, #USER_DATA
    stp     x12, x14, [x10, #0]         // x0 = tag, x1 = data
    add     x14, x13, #USER_GUARD
    stp     x14, x13, [x10, #16]        // x2 = guard, x3 = text
    address x14, _start
    address x15, arm_boot_info
    ldr     x15, [x15, #BOOT_UART]
    stp     x14, x15, [x10, #32]        // x4 = kernel, x5 = UART
    ldur    x14, [x19, #(USER_PRIVATE + 8 * (1 - \index))]
    str     x14, [x10, #48]             // x6 = the other task's private page
    .if     \index == 0
    ldur    w14, [x19, #USER_CLIENT_ARG]
    str     x14, [x10, #56]             // x7 = client argument, zero-extended; the service keeps 0
    .endif
    add     x14, x13, #USER_STACK_TOP
    stp     x12, x14, [x10, #FRAME_X20] // x20 = tag, x21 = stack top
    str     x14, [x10, #FRAME_SP_EL0]
    add     x14, x13, #USER_DATA
    add     x14, x14, #(0x400 + 0x100 * \index)
    str     x14, [x10, #FRAME_TPIDR]    // per-thread TLS/TEB base in TPIDR_EL0
    mov     x14, #USER_SPSR
    address x15, arm_boot_info
    ldr     x15, [x15, #BOOT_IRQ_KIND]
    cmp     x15, #3                     // ArmFdtRanges.IrqAppleAic
    b.ne    2f
    mov     x14, #USER_SPSR_FIQ
2:  stp     x13, x14, [x10, #FRAME_ELR]
    str     x12, [x10, #FRAME_Q31]
    ldur    x14, [x19, #(USER_TTBR0 + 8 * \index)]
    str     x14, [x10, #FRAME_TTBR0]
    str     x10, [x19, #(STATE_FRAME0 + 8 * \index)]
    .endm

    .text
    .global arm_vectors
    .balign 2048
arm_vectors:
    .irp    index, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15
    .balign 128
    .if     \index == IRQ_CUR_SPX
    b       el1_irq
    .elseif \index == SYNC_LOWER_A64
    b       user_sync
    .elseif \index == IRQ_LOWER_A64
    b       user_irq
    .elseif \index == FIQ_LOWER_A64
    b       user_fiq
    .else
    mov     x1, #\index
    b       fatal
    .endif
    .endr
    .balign 128

// EL1 IRQ handler (timer PPI 30, PCIe INTx SPIs 35..38, SGIs 0..15).
// Runs entirely in assembly with no heap/FP use; preserves all registers.
// el1_irq_state layout:
//   +0  timerCounter (KPtr: +0 count, +8 waiter)
//   +8  rtArea (KPtr)
//   +16 gicKind (1=GICv2, 2=GICv3, 3=AIC)
//   +24 gicDistBase
//   +32 gicCpuOrRedistBase
//   +64..+319  8 PCIe INTx entries x 32 bytes: { intid; isrAddr; wake1; wake2 }
el1_irq:
    sub     sp, sp, #192
    stp     x0, x1, [sp, #0]
    stp     x2, x3, [sp, #16]
    stp     x4, x5, [sp, #32]
    stp     x6, x7, [sp, #48]
    stp     x8, x9, [sp, #64]
    stp     x10, x11, [sp, #80]
    stp     x12, x13, [sp, #96]
    stp     x14, x15, [sp, #112]
    stp     x16, x17, [sp, #128]
    stp     x18, x29, [sp, #144]
    mrs     x9, elr_el1
    mrs     x10, spsr_el1
    stp     x30, x9, [sp, #160]
    str     x10, [sp, #176]

    address x11, arm_boot_info
    ldr     x11, [x11, #BOOT_EL1_IRQ_STATE]
    cbz     x11, .Lel1_irq_ret

    ldr     x12, [x11, #16]             // gicKind
    cmp     x12, #1                     // GICv2?
    b.eq    .Lel1_ack_v2
    mrs     x9, icc_iar1_el1
    dsb     sy
    b       .Lel1_acked
.Lel1_ack_v2:
    ldr     x13, [x11, #32]             // GICC base
    cbz     x13, .Lel1_irq_ret
    ldr     w9, [x13, #0x0c]
    and     x9, x9, #0x3ff
    dsb     sy
.Lel1_acked:
    cmp     x9, #1020
    b.hs    .Lel1_irq_ret               // spurious

    cmp     x9, #30                     // ARM Generic Physical Timer PPI 30
    b.ne    .Lel1_not_timer

    msr     cntp_ctl_el0, xzr           // clear timer level before EOI
    isb
    // Set RuntimeContext.PreemptPending (+1568) on running managed process if active
    ldr     x13, [x11, #8]              // rtArea
    cbz     x13, .Lel1_timer_sig
    mrs     x14, mpidr_el1
    and     x14, x14, #0xff
    add     x15, x13, #256
    ldrb    w14, [x15, x14]
    cbz     w14, .Lel1_timer_sig
    sub     x14, x14, #1
    lsl     x14, x14, #8
    add     x14, x14, #4096
    add     x16, x13, x14               // perCpuBlock(cpu)
    ldr     x17, [x16, #160]            // spinDepth: never preempt inside spinlock / NoPreempt
    cbnz    x17, .Lel1_timer_sig
    ldr     x15, [x16, #168]            // curCtx
    cbz     x15, .Lel1_timer_sig
    mov     x16, #1
    str     x16, [x15, #1568]           // RuntimeContext.PreemptPending = 1
.Lel1_timer_sig:
    ldr     x0, [x11, #0]               // timerCounter
    cbz     x0, .Lel1_eoi
    bl      el1_signal_counter
    b       .Lel1_eoi

.Lel1_not_timer:
    cmp     x9, #32
    b.lo    .Lel1_eoi                   // SGI (0..15) or other PPI: just EOI
    // Scan 8 PCIe INTx entries at [x11 + 64 .. +319]
    add     x13, x11, #64
    mov     x14, #8
.Lel1_spi_loop:
    ldr     x15, [x13, #0]              // registered intid
    cmp     x15, x9
    b.ne    .Lel1_spi_next
    ldr     x16, [x13, #8]              // VirtIO ISR_STATUS MMIO address
    cbz     x16, .Lel1_spi_w1
    ldrb    w17, [x16]                  // read deasserts level INTx
    dsb     sy
.Lel1_spi_w1:
    ldr     x0, [x13, #16]              // wake1 counter
    cbz     x0, .Lel1_spi_w2
    bl      el1_signal_counter
.Lel1_spi_w2:
    ldr     x0, [x13, #24]              // wake2 counter
    cbz     x0, .Lel1_spi_next
    bl      el1_signal_counter
.Lel1_spi_next:
    add     x13, x13, #32
    subs    x14, x14, #1
    b.ne    .Lel1_spi_loop

.Lel1_eoi:
    cmp     x12, #1
    b.eq    .Lel1_eoi_v2
    msr     icc_eoir1_el1, x9
    isb
    b       .Lel1_irq_ret
.Lel1_eoi_v2:
    ldr     x13, [x11, #32]
    str     w9, [x13, #0x10]
    dsb     sy

.Lel1_irq_ret:
    ldr     x10, [sp, #176]
    ldp     x30, x9, [sp, #160]
    msr     elr_el1, x9
    msr     spsr_el1, x10
    ldp     x18, x29, [sp, #144]
    ldp     x16, x17, [sp, #128]
    ldp     x14, x15, [sp, #112]
    ldp     x12, x13, [sp, #96]
    ldp     x10, x11, [sp, #80]
    ldp     x8, x9, [sp, #64]
    ldp     x6, x7, [sp, #48]
    ldp     x4, x5, [sp, #32]
    ldp     x2, x3, [sp, #16]
    ldp     x0, x1, [sp, #0]
    add     sp, sp, #192
    eret

// Atomically increment IRQ counter [x0] and transition waiter [x0+8] from SLEEPING(3) -> READY(1).
// Clobbers x1, x2, x3, x4 only (preserves x9..x18).
el1_signal_counter:
1:  ldaxr   x1, [x0]
    add     x1, x1, #1
    stlxr   w2, x1, [x0]
    cbnz    w2, 1b
    ldr     x1, [x0, #8]                // waiter wait-cell ptr
    cbz     x1, 3f
    mov     x3, #1                      // READY
2:  ldaxr   x2, [x1]
    cmp     x2, #3                      // SLEEPING?
    b.ne    4f
    stlxr   w4, x3, [x1]
    cbnz    w4, 2b
3:  ret
4:  clrex
    ret

// x1 = vector index. Never returns, so it takes over task 0's stack rather than trust sp.
fatal:
    msr     daifset, #0xf
    mrs     x2, esr_el1
    mrs     x3, elr_el1
    mrs     x4, far_el1
    enable_fp x10
    address x9, arm_boot_info
    ldr     x0, [x9, #BOOT_UART]
    cbz     x0, park
    str     xzr, [x9, #BOOT_UART]       // a fault while reporting parks instead of recursing
    address x9, arm_task0_top
    mov     sp, x9
    mov     x29, xzr
    bl      arm_exception
park:
    wfe
    b       park

// System call or fault from a task. No interrupt is acknowledged here, so none is ended. The timer
// keeps running unless the task gives up its turn or the run finishes.
user_sync:
    save_user
    address x19, arm_boot_info
    add     x19, x19, #BOOT_STATE
    mov     x0, x19
    mov     x1, sp
    mrs     x2, esr_el1
    mrs     x3, far_el1
    // (state, frame, esr, far) -> 0 fatal, 1 resume, 2 finish with STATE_RESULT, else next frame
    bl      arm_user_sync
    cbz     x0, 1f
    ldr     x9, [x19, #STATE_PAGE_REQUESTED]
    ldr     x10, [x19, #STATE_PAGE_COMMITTED]
    cmp     x9, x10
    b.eq    2f
    mov     x20, x0                     // the task's x20 is in its frame
    sub     x0, x19, #BOOT_STATE
    bl      arm_user_page_commit        // (arm_boot_info) -> 1, anything else is failure
    cmp     x0, #1
    b.ne    3f
    mov     x0, x20
2:  cmp     x0, #1
    b.eq    resume                      // same task, rest of its quantum

    msr     cntp_ctl_el0, xzr           // off before finish, or before dispatch starts a new quantum
    isb
    cmp     x0, #2
    b.eq    finish
    mov     sp, x0
    b       dispatch

1:  mov     x1, #SYNC_LOWER_A64         // ESR, ELR and FAR still describe the task's exception
    b       fatal

3:  msr     cntp_ctl_el0, xzr           // mappings are not as requested: no task may run again
    isb
    str     xzr, [x19, #STATE_RESULT]
    b       finish

user_fiq:
    save_user
    mrs     x9, cntp_ctl_el0
    tbz     x9, #0, resume              // ENABLE (bit 0) must be set
    tbz     x9, #2, resume              // ISTATUS (bit 2) must be set
    msr     cntp_ctl_el0, xzr           // clear timer level before scheduling
    isb
    mov     x2, #30                     // Apple AIC FIQ physical timer virtual ID
    address x19, arm_boot_info
    add     x19, x19, #BOOT_STATE
    mov     x0, x19
    mov     x1, sp
    bl      arm_irq_tick
    cbz     x0, finish
    mov     sp, x0
    b       dispatch

user_irq:
    save_user
    mrs     x2, icc_iar1_el1
    dsb     sy
    sub     x9, x2, #1020
    cmp     x9, #3
    b.ls    resume                      // 1020-1023: nothing acknowledged, timer still armed

    msr     cntp_ctl_el0, xzr           // drop the level before EOI deactivates it
    isb
    msr     icc_eoir1_el1, x2
    isb
    address x19, arm_boot_info
    add     x19, x19, #BOOT_STATE
    mov     x0, x19
    mov     x1, sp
    bl      arm_irq_tick                // (state, frame, intid) -> next frame, or 0 to finish
    cbz     x0, finish
    mov     sp, x0

// sp = frame of the current task, x19 = state: enter its address space and start a one-shot quantum.
dispatch:
    ldr     x9, [x19, #STATE_CURRENT]
    add     x9, x19, x9, lsl #3
    ldur    x0, [x9, #USER_TTBR0]
    bl      arm_user_switch             // clobbers x30 only
    clrex                               // the last task's exclusive reservation is not this one's
    ldr     x9, [x19, #STATE_QUANTUM]
    msr     cntp_tval_el0, x9
    mov     x9, #1                      // ENABLE, not IMASK
    msr     cntp_ctl_el0, x9
    isb
resume:
    frame_q0_q31 ldp
    ldp     x30, x9, [sp, #FRAME_X30]
    ldp     x10, x11, [sp, #FRAME_SPSR]
    ldp     x12, x13, [sp, #FRAME_FPSR]
    ldr     x14, [sp, #FRAME_TPIDR]
    msr     elr_el1, x9
    msr     spsr_el1, x10
    msr     fpcr, x11
    msr     fpsr, x12
    msr     sp_el0, x13
    msr     tpidr_el0, x14
    msr     tpidrro_el0, xzr            // isolate EL0 read-only TLS register across tasks
    frame_x0_x29 ldp
    add     sp, sp, #FRAME_BYTES
    eret

// x19 = state; the timer is already off and exception entry left DAIF fully masked.
finish:
    address x9, arm_boot_info
    ldr     x9, [x9, #BOOT_IRQ_KIND]
    cmp     x9, #3                      // Apple AIC has no GICv3 icc_* sysregs
    b.eq    1f
    msr     icc_igrpen1_el1, xzr
    isb
1:  ldr     x9, [x19, #STATE_BOOT_SP]
    mov     sp, x9
    ldur    x0, [x19, #BOOT_TTBR0]
    bl      arm_user_switch
    ldr     x0, [x19, #STATE_RESULT]
    b       return

// x0 = device tree, x1 = arm_boot_info -> x0 = timer ticks, or 0 on failure.
// Called and returns with DAIF fully masked; IRQs are unmasked only by eret into a task.
    .global arm_interrupt
arm_interrupt:
    stp     x29, x30, [sp, #-208]!
    mov     x29, sp
    boot_x19_x28 stp
    enable_fp x21
    boot_d8_d15 stp
    mrs     x22, vbar_el1
    mrs     x23, fpcr
    mrs     x24, fpsr
    mrs     x25, sp_el0
    mrs     x26, tpidr_el0
    stp     x21, x22, [sp, #160]
    stp     x23, x24, [sp, #176]
    stp     x25, x26, [sp, #192]

    add     x19, x1, #BOOT_STATE
    address x9, arm_vectors
    msr     vbar_el1, x9
    msr     cntp_ctl_el0, xzr
    isb

    mov     x1, x19
    mrs     x2, mpidr_el1
    mrs     x3, cntfrq_el0
    bl      arm_gic_init                // (dtb, state, mpidr, cntfrq) -> 1 GICv3, 2 Apple AIC FIQ, 0 fail
    cbz     x0, return
    dsb     sy
    cmp     x0, #2                      // Apple AIC FIQ: skip GICv3 ICC_* sysregs!
    b.eq    .Laic_ready

    mrs     x9, icc_sre_el1
    orr     x9, x9, #1                  // SRE: system register interface
    msr     icc_sre_el1, x9
    isb
    mrs     x9, icc_sre_el1
    and     x0, x9, #1
    cbz     x0, return                  // refused by a higher EL
    mov     x9, #0xff                   // admit every priority
    msr     icc_pmr_el1, x9
    mrs     x9, icc_ctlr_el1
    bic     x9, x9, #2                  // EOImode 0: EOI drops priority and deactivates
    msr     icc_ctlr_el1, x9
    isb
    mov     x9, #1
    msr     icc_igrpen1_el1, x9
    isb

.Laic_ready:

    address x9, user_labels
    str     x9, [x19, #STATE_USER_LABELS]
    init_task arm_task0_top, 0
    init_task arm_task1_top, 1
    mov     x9, sp
    str     x9, [x19, #STATE_BOOT_SP]
    ldr     x9, [x19, #STATE_FRAME0]
    mov     sp, x9
    b       dispatch

// sp = bootstrap frame, x0 = result.
return:
    ldp     x21, x22, [sp, #160]
    ldp     x23, x24, [sp, #176]
    ldp     x25, x26, [sp, #192]
    msr     fpcr, x23
    msr     fpsr, x24
    msr     sp_el0, x25
    msr     tpidr_el0, x26
    boot_d8_d15 ldp
    msr     vbar_el1, x22
    msr     cpacr_el1, x21
    isb
    boot_x19_x28 ldp
    ldp     x29, x30, [sp], #208
    ret

// Physical addresses for F#: user code bounds (the end excludes page padding and need not be page
// aligned), the expected traps in order, the kernel start, the bounds of the shim that managed F# calls,
// the grant probes, the shim's only svc.
    .section .rodata, "a"
    .balign 8
user_labels:
    .quad   arm_user_entry, arm_user_code_end
    .quad   arm_user_svc, arm_user_unknown
    .quad   arm_user_perm, arm_user_guard, arm_user_kernel, arm_user_device, arm_user_peer
    .quad   _start
    .quad   arm_user_syscall, arm_user_syscall_end
    .quad   arm_user_grant_before, arm_user_grant_after, arm_user_grant_readonly, arm_user_grant_revoked
    .quad   arm_user_ipc
