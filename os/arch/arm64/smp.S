// arm64 secondary CPU startup through PSCI CPU_ON, at EL1 on an identity map.
// The F# side fills and checks the slots; this file owns CPU entry, ordering and deadlines.
// x18 is reserved and never touched.
//
// Each slot has a request sequence, written only by the primary, and an acknowledgment, written
// only by its secondary. Both start at 0. Sequence 1 is arm_smp_work; sequence r + 1 is exchange
// round r. A side writes its payload, store-releases its sequence, and touches that payload again
// only after load-acquiring the other side's matching sequence.

    .equ    INFO_ROOT,      0x100   // TTBR0 root, physical, 4 KiB aligned
    .equ    INFO_VERIFIED,  0x300   // secondaries verified so far
    .equ    INFO_SUM,       0x308   // sum of the verified secondaries' results
    .equ    INFO_CONDUIT,   0x318   // 1 = HVC, 2 = SMC
    .equ    INFO_EXCHANGES, 0x320   // exchanges accepted so far
    .equ    INFO_FAILURE,   0x330   // FAIL_*, zeroed by prepare

    .equ    FAIL_TIMEOUT,   1
    .equ    FAIL_DATA,      2
    .equ    FAIL_SETUP,     3

    .equ    SLOT_SHIFT,     7       // 128-byte slots
    .equ    SLOT_TARGET,    8       // target MPIDR
    .equ    SLOT_REQUEST,   40      // primary -> secondary
    .equ    SLOT_ACK,       48      // secondary -> primary
    .equ    SLOT_RELEASE,   96      // Apple spin-table cpu-release-addr
    .equ    STACK_SHIFT,    14      // 16 KiB stacks
    .equ    MAX_CPUS,       8

    .equ    ROUNDS_SHIFT,   7       // 128 exchange rounds per secondary
    .equ    LAST_SEQ,       (1 << ROUNDS_SHIFT) + 1
    .equ    ACK_TIMEOUT,    0xffe   // terminal acknowledgments, never valid sequences
    .equ    ACK_DATA,       0xfff

    // This CPU's affinity fields, the form PSCI and the device tree use.
    .macro  read_mpidr reg, tmp
    mrs     \reg, mpidr_el1
    mov     \tmp, #0xffffff
    movk    \tmp, #0xff, lsl #32
    and     \reg, \reg, \tmp
    .endm

    // start = now, limit = ticks in two seconds.
    .macro  start_deadline start, limit
    mrs     \limit, cntfrq_el0
    lsl     \limit, \limit, #1
    isb
    mrs     \start, cntpct_el0
    .endm

    // Branch to expired once limit ticks have passed since start. Clobbers x9.
    .macro  check_deadline start, limit, expired
    isb
    mrs     x9, cntpct_el0
    sub     x9, x9, \start
    cmp     x9, \limit
    b.hs    \expired
    yield
    .endm

    .text

// arm_smp(x0 = device tree, x1 = boot info) -> x0 = 1 + INFO_SUM once every secondary is verified
// and has completed every exchange, so 1 on a uniprocessor; 0 on error, with the reason in
// INFO_FAILURE. Boot CPU, MMU on.
    .balign 4
    .global arm_smp
    .type   arm_smp, %function
arm_smp:
    stp     x29, x30, [sp, #-96]!
    mov     x29, sp
    stp     x19, x20, [sp, #16]
    stp     x21, x22, [sp, #32]
    stp     x23, x24, [sp, #48]
    stp     x25, x26, [sp, #64]
    stp     x27, x28, [sp, #80]

    mov     x19, x1                 // boot info
    adrp    x20, smp_slots
    add     x20, x20, :lo12:smp_slots
    mov     x2, x20
    read_mpidr x3, x9
    bl      arm_smp_prepare         // (dtb, info, slots, own MPIDR) -> valid CPU count, 0 on error
    cbz     x0, .Lsetup
    mov     x21, x0                 // CPU count
    subs    x22, x0, #1             // secondary count
    b.eq    .Ldone                  // uniprocessor: prepare zeroed INFO_SUM, so returns 1

    ldr     x25, [x19, #INFO_ROOT]
    cbz     x25, .Lsetup
    tst     x25, #0xfff             // the low bits carry the slot index
    b.ne    .Lsetup
    ldr     x26, [x19, #INFO_CONDUIT] // validated by prepare

    // One deadline covers the launches and every sequence.
    start_deadline x24, x28
    cbz     x28, .Lsetup

    // Launch every secondary and release its first request.
    cmp     x26, #3                 // conduit 3 = Apple spin-table / PMGR RVBAR
    b.eq    .Llaunch_apple_init
    mov     x23, #0
.Llaunch:
    add     x27, x20, x23, lsl #SLOT_SHIFT
    movz   x0, #0x0003             // PSCI CPU_ON, 64-bit = 0xc4000003
    movk    x0, #0xc400, lsl #16
    ldr     x1, [x27, #SLOT_TARGET]
    adrp    x2, smp_secondary       // identity map: this is the physical address
    add     x2, x2, :lo12:smp_secondary
    orr     x3, x25, x23            // context = root | index
    dsb     sy                      // tables and slots are visible before the CPU starts
    cmp     x26, #1
    b.ne    1f
    hvc     #0
    b       2f
1:  smc     #0
2:  cbnz    w0, .Lsetup             // PSCI status is a signed 32-bit value
    mov     x9, #1
    add     x10, x27, #SLOT_REQUEST
    stlr    x9, [x10]
    add     x23, x23, #1
    cmp     x23, x22
    b.lo    .Llaunch
    b       .Llaunch_done

.Llaunch_apple_init:
    // Publish TTBR0 root and secondary count into uncached-cleaned globals for spin-table secondaries.
    adrp    x9, smp_apple_root
    add     x9, x9, :lo12:smp_apple_root
    str     x25, [x9]
    dc      cvac, x9
    adrp    x9, smp_apple_count
    add     x9, x9, :lo12:smp_apple_count
    str     x22, [x9]
    dc      cvac, x9
    // Clean smp_slots so MMU-off secondaries read expected MPIDRs accurately.
    mov     x9, x20
    add     x10, x20, #(MAX_CPUS << SLOT_SHIFT)
3:  dc      cvac, x9
    add     x9, x9, #64
    cmp     x9, x10
    b.lo    3b
    dsb     sy

    adrp    x2, smp_secondary_apple
    add     x2, x2, :lo12:smp_secondary_apple
    mov     x23, #0
.Llaunch_apple:
    add     x27, x20, x23, lsl #SLOT_SHIFT
    ldr     x11, [x27, #SLOT_RELEASE]
    cbz     x11, .Lsetup
    mov     x9, #1
    add     x10, x27, #SLOT_REQUEST
    stlr    x9, [x10]
    str     x2, [x11]
    dc      cvac, x11
    dsb     sy
    sev
    add     x23, x23, #1
    cmp     x23, x22
    b.lo    .Llaunch_apple

.Llaunch_done:

    // For each sequence, in slot order: check the answer, then release that slot's next request.
    mov     x26, #1                 // sequence; the conduit is no longer needed
.Lsequence:
    mov     x23, #0
.Lcollect:
    add     x27, x20, x23, lsl #SLOT_SHIFT
    add     x10, x27, #SLOT_ACK
    sub     x11, x26, #1            // still working on this sequence
1:  ldar    x9, [x10]
    cmp     x9, x26
    b.eq    2f
    cmp     x9, x11
    b.ne    .Lrejected
    check_deadline x24, x28, .Ltimeout
    b       1b
2:  mov     x0, x19                 // the acquire above makes the response readable
    mov     x1, x27
    subs    x2, x26, #1             // exchange round
    b.ne    3f
    mov     x2, x21
    bl      arm_smp_verify          // (info, slot, CPU count) -> 1, updates INFO_VERIFIED and _SUM
    b       4f
3:  bl      arm_smp_accept          // (info, slot, round) -> 1, updates INFO_EXCHANGES
4:  cmp     x0, #1
    b.ne    .Ldata
    cmp     x26, #LAST_SEQ
    b.eq    5f
    mov     x0, x27
    mov     x1, x26                 // the next sequence's round
    bl      arm_smp_issue           // (slot, round) -> 1
    cmp     x0, #1
    b.ne    .Ldata
    add     x9, x26, #1
    add     x10, x27, #SLOT_REQUEST
    stlr    x9, [x10]               // publishes the challenge
5:  add     x23, x23, #1
    cmp     x23, x22
    b.lo    .Lcollect
    add     x26, x26, #1
    cmp     x26, #LAST_SEQ
    b.ls    .Lsequence

    ldr     x9, [x19, #INFO_VERIFIED]
    cmp     x9, x22
    b.ne    .Ldata
    ldr     x9, [x19, #INFO_EXCHANGES]
    cmp     x9, x22, lsl #ROUNDS_SHIFT
    b.ne    .Ldata
.Ldone:
    ldr     x0, [x19, #INFO_SUM]
    add     x0, x0, #1
    b       .Lreturn

.Lrejected:                         // x9 = neither this sequence nor the previous one
    cmp     x9, #ACK_TIMEOUT
    b.eq    .Ltimeout
.Ldata:
    mov     x9, #FAIL_DATA
    b       .Lfail
.Ltimeout:
    mov     x9, #FAIL_TIMEOUT
    b       .Lfail
.Lsetup:
    mov     x9, #FAIL_SETUP
.Lfail:                             // running secondaries reach their own deadline and park
    str     x9, [x19, #INFO_FAILURE]
    mov     x0, #0
.Lreturn:
    ldp     x19, x20, [sp, #16]
    ldp     x21, x22, [sp, #32]
    ldp     x23, x24, [sp, #48]
    ldp     x25, x26, [sp, #64]
    ldp     x27, x28, [sp, #80]
    ldp     x29, x30, [sp], #96
    ret
    .size   arm_smp, . - arm_smp

// Apple Silicon spin-table secondary entry: x0..x3 = 0, MMU off, EL1.
// Locate our slot index by matching MPIDR_EL1 against smp_slots[i].expected, load root, then join smp_secondary.
    .balign 4
    .type   smp_secondary_apple, %function
smp_secondary_apple:
    msr     daifset, #0xf
    read_mpidr x10, x11
    adrp    x12, smp_apple_count
    add     x12, x12, :lo12:smp_apple_count
    ldr     x12, [x12]
    adrp    x13, smp_slots
    add     x13, x13, :lo12:smp_slots
    mov     x14, #0
1:  cmp     x14, x12
    b.hs    .Lpark
    add     x15, x13, x14, lsl #SLOT_SHIFT
    ldr     x16, [x15, #SLOT_TARGET]
    cmp     x16, x10
    b.eq    2f
    add     x14, x14, #1
    b       1b
2:  adrp    x15, smp_apple_root
    add     x15, x15, :lo12:smp_apple_root
    ldr     x0, [x15]
    orr     x0, x0, x14             // x0 = root | slot_index (exact same ABI as smp_secondary!)

// PSCI entry: x0 = root | index, MMU off, EL1 or EL2. No memory data access until the MMU is on, so a
// failure before then just parks and the boot CPU reaches its deadline.
    .balign 4
    .type   smp_secondary, %function
smp_secondary:
    msr     daifset, #0xf
    mrs     x9, CurrentEL
    cmp     x9, #(2 << 2)
    b.ne    .Lsmp_at_el1
    bl      el2_hv_secondary_init   // sets VBAR_EL2 + per-CPU EL2 stack, preserves x0, ERETs here at EL1
.Lsmp_at_el1:
    msr     spsel, #1
    adrp    x9, arm_vectors
    add     x9, x9, :lo12:arm_vectors
    msr     vbar_el1, x9
    isb
    and     x19, x0, #0xfff         // slot index
    and     x0, x0, #~0xfff         // root
    cmp     x19, #MAX_CPUS
    b.hs    .Lpark
    adrp    x9, smp_stacks
    add     x9, x9, :lo12:smp_stacks
    add     x10, x19, #1
    add     x9, x9, x10, lsl #STACK_SHIFT
    mov     sp, x9                  // top of this CPU's stack
    mov     x29, xzr
    mov     x30, xzr
    bl      arm_mmu_enable
    cmp     w0, #1
    b.ne    .Lpark
    mrs     x9, sctlr_el1
    tbz     x9, #0, .Lpark          // SCTLR_EL1.M

    adrp    x20, smp_slots
    add     x20, x20, :lo12:smp_slots
    add     x20, x20, x19, lsl #SLOT_SHIFT
    read_mpidr x19, x9              // the slot index is no longer needed
    add     x24, x20, #SLOT_REQUEST
    add     x25, x20, #SLOT_ACK
    mov     x21, #1                 // sequence
    start_deadline x22, x23         // one deadline for every sequence
.Lrequest:
    sub     x10, x21, #1            // the next request is not released yet
1:  ldar    x9, [x24]
    cmp     x9, x21
    b.eq    2f
    cmp     x9, x10
    b.ne    .Lbad
    check_deadline x22, x23, .Lexpired
    b       1b
2:  mov     x0, x20                 // the acquire above makes the request readable
    mov     x1, x19
    subs    x2, x21, #1             // exchange round
    b.ne    3f
    bl      arm_smp_work            // (slot, own MPIDR) -> 1 on success
    b       4f
3:  bl      arm_smp_answer          // (slot, own MPIDR, round) -> 1 on success
4:  cmp     x0, #1
    b.ne    .Lbad
    stlr    x21, [x25]              // publishes the response fields
    add     x21, x21, #1
    cmp     x21, #LAST_SEQ
    b.ls    .Lrequest
    b       .Lfinished              // the last reply is out: nothing more is requested
.Lexpired:
    mov     x9, #ACK_TIMEOUT
    b       .Lstop
.Lbad:
    mov     x9, #ACK_DATA
.Lstop:
    stlr    x9, [x25]
.Lfinished:
    dsb     ishst
.Lpark:
    wfe
    b       .Lpark
    .size   smp_secondary, . - smp_secondary

    .bss
    .balign 64
smp_apple_root:
    .quad   0
smp_apple_count:
    .quad   0
    .balign 128
smp_slots:
    .space  MAX_CPUS << SLOT_SHIFT
    .balign 4096
smp_stacks:
    .space  MAX_CPUS << STACK_SHIFT
