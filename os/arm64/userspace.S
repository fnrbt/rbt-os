// AArch64 EL1 mechanics for the two boot user address spaces. Table contents,
// allocation and argument validation are F# policy (arm_user_tables and
// arm_user_page_step); only the TTBR0 switch, cache/TLB maintenance and
// hardware-walk checks live here.

        // bootInfo fields. The pairs are indexed by task.
        .equ    BI_UART,        0x008
        .equ    BI_KERNEL_ROOT, 0x100
        .equ    BI_USER_TTBR,   0x180
        .equ    BI_USER_DATA,   0x190
        .equ    BI_USER_TEXT,   0x1a0

        // bootInfo fields of the page granted between the tasks.
        .equ    BI_GRANT_PA,      0x500
        .equ    BI_GRANT_CLIENT,  0x508 // PA the walker gave the client, read-write
        .equ    BI_GRANT_SERVICE, 0x510 // PA the walker gave the service, read-only
        .equ    BI_GRANT_WANTED,  0x518 // GRANT_* state requested
        .equ    BI_GRANT_STATE,   0x520 // GRANT_* state the tables hold
        .equ    BI_GRANT_SEEN,    0x528 // evidence bits of every state verified

        // bootInfo fields of the managed image and window (heap, then stack).
        .equ    BI_MANAGED_SOURCE, 0x8f8 // service source, then client source
        .equ    BI_MANAGED_IMAGE,  0x908 // private copies, by task
        .equ    BI_MANAGED_WINDOW, 0x918 // private windows, by task
        .equ    BI_MANAGED_SEEN,   0x928 // PA the walker gave each window, by task
        .equ    BI_ASID_TLBI,      0xd40 // targeted TLBI ASIDE1IS shootdown counter

        // Grant states: who maps the page. The client is task 0, the service task 1.
        .equ    GRANT_RETIRED, 0        // nobody, for good
        .equ    GRANT_CLIENT,  1        // client, read-write
        .equ    GRANT_SERVICE, 2        // service, read-only
        .equ    GRANT_TRANSIT, 3        // nobody, between owners

        // Evidence bit of each state, in nibble number GRANT_*.
        .equ    GRANT_EVIDENCE, 0x8214

        // User layout: text at 0x4000000000, the rest as page offsets from it.
        .equ    USER_BASE_HI,    0x40   // bits 47:32
        .equ    TEXT_GUARD_PAGE, 0x10
        .equ    DATA_PAGE,       0x11
        .equ    STACK_LO_GUARD,  0x12
        .equ    STACK_PAGE,      0x13
        .equ    STACK_HI_GUARD,  0x17
        .equ    GRANT_PAGE,      0x19
        .equ    IMAGE_LO_GUARD,  0x1f
        .equ    IMAGE_PAGE,      0x20   // text, then constants, both read-only
        .equ    IMAGE_DATA_PAGE, 0x29
        .equ    IMAGE_HI_GUARD,  0x2a
        .equ    WINDOW_LO_GUARD, 0x3ff
        .equ    WINDOW_PAGE,     0x400
        .equ    WINDOW_HI_GUARD, 0x600

        .equ    IMAGE_TEXT_PAGES, 8
        .equ    WINDOW_PAGES,     0x200

        // PAR_EL1.FST[5:2]: fault class without the level.
        .equ    FAULT_TRANSLATION, 1
        .equ    FAULT_PERMISSION, 3

        .text

// arm_user_switch(x0 = TTBR0 value, ASID in bits 55:48)
//
// Switches this CPU only and clobbers nothing beyond the caller's bl. No DSB or
// TLBI is needed: once arm_user_prepare has published the roots, only the grant
// page's leaf in each user L3 changes, and arm_user_page_commit publishes and
// invalidates every such change for all CPUs and ASIDs itself. Kernel leaves
// are the same global entries in every root, and each root keeps its own ASID
// (kernel 0, users 1 and 2) forever.
        .global arm_user_switch
        .type   arm_user_switch, %function
        .balign 4
arm_user_switch:
        msr     ttbr0_el1, x0
        isb
        ret
        .size   arm_user_switch, . - arm_user_switch

// arm_tlbi_asid(x0 = asid)
//
// Targeted inner-shareable TLB shootdown for a single ASID across all CPUs (SMP-safe).
// Masks `x0` to active TCR_EL1.AS width (16-bit when AS=1, 8-bit when AS=0) so upper bits
// can never pollute TLBI ASIDE1IS or silently alias ASID 256 to kernel ASID 0.
// Preserves all registers except x0, x9 and x30.
        .global arm_tlbi_asid
        .type   arm_tlbi_asid, %function
        .balign 4
arm_tlbi_asid:
        mrs     x9, tcr_el1
        tbnz    x9, #36, 1f             // TCR_EL1.AS = 1 => 16-bit ASID
        and     x0, x0, #0xff           // 8-bit ASID width
        b       2f
1:      and     x0, x0, #0xffff         // 16-bit ASID width
2:      lsl     x0, x0, #48             // ASID in bits [63:48]
        dsb     ishst
        tlbi    aside1is, x0
        dsb     ish
        isb
        ret
        .size   arm_tlbi_asid, . - arm_tlbi_asid

// arm_tlbi_va(x0 = va)
//
// Inner-shareable break-before-make VA TLB invalidation across all ASIDs (VAAE1IS).
        .global arm_tlbi_va
        .type   arm_tlbi_va, %function
        .balign 4
arm_tlbi_va:
        lsr     x0, x0, #12
        and     x0, x0, #0x00000fffffffffff
        dsb     ishst
        tlbi    vaae1is, x0
        dsb     ish
        isb
        ret
        .size   arm_tlbi_va, . - arm_tlbi_va

// These checks clobber x9, x10 and flags, and branch to \bad if not satisfied.

// Require EL0 access \op to \va to translate as Normal WB. Leaves PAR_EL1 in x9.
        .macro  user_allowed op, va, bad=.Luser_bad
        at      \op, \va
        isb
        mrs     x9, par_el1
        tbnz    x9, #0, \bad            // PAR.F
        lsr     x10, x9, #56            // PAR.ATTR
        cmp     x10, #0xff
        b.ne    \bad
        .endm

// As user_allowed, and the output page must be the one at \pa.
        .macro  user_maps op, va, pa, bad=.Luser_bad
        user_allowed \op, \va, \bad
        ubfx    x10, x9, #12, #36       // PAR.PA[47:12]
        cmp     x10, \pa, lsr #12
        b.ne    \bad
        .endm

// Require EL0 access \op to \va to fault with \class, at any level.
        .macro  user_denied op, va, class, bad=.Luser_bad
        at      \op, \va
        isb
        mrs     x9, par_el1
        tbz     x9, #0, \bad
        ubfx    x10, x9, #3, #4         // PAR.FST[5:2]
        cmp     x10, #\class
        b.ne    \bad
        .endm

// Require the pages from \va up to \end to map the contiguous pages from \pa,
// read-only or writable for EL0. Advances \va to \end, and \pa with it.
        .macro  user_range_ro va, end, pa
.Lrange_ro\@:
        user_maps       s1e0r, \va, \pa
        user_denied     s1e0w, \va, FAULT_PERMISSION
        add     \va, \va, #0x1000
        add     \pa, \pa, #0x1000
        cmp     \va, \end
        b.lo    .Lrange_ro\@
        .endm

        .macro  user_range_rw va, end, pa
.Lrange_rw\@:
        user_maps       s1e0w, \va, \pa
        add     \va, \va, #0x1000
        add     \pa, \pa, #0x1000
        cmp     \va, \end
        b.lo    .Lrange_rw\@
        .endm

// Clean the data cache from \at up to \end to the point of unification, in
// steps of \line bytes. \at must be line aligned.
        .macro  clean_range at, end, line
.Lclean\@:
        dc      cvau, \at
        add     \at, \at, \line
        cmp     \at, \end
        b.lo    .Lclean\@
        .endm

// x0 = user_grant_check(x19 = bootInfo)
//
// Returns 1 if the hardware walker finds the grant page mapped in both tasks
// exactly as BI_GRANT_STATE says, and records the evidence; otherwise 0. The
// page itself is never accessed. Clobbers x0-x10 and leaves a user root
// installed: the caller restores TTBR0.
        .type   user_grant_check, %function
        .balign 4
user_grant_check:
        mov     x7, x30                 // arm_user_switch clobbers only x30
        ldr     x6, [x19, #BI_GRANT_STATE]
        cmp     x6, #GRANT_TRANSIT      // the highest state
        b.hi    .Lgrant_bad
        ldr     x4, [x19, #BI_GRANT_PA]
        cbz     x4, .Lgrant_bad
        movz    x3, #USER_BASE_HI, lsl #32
        add     x3, x3, #GRANT_PAGE, lsl #12

        ldr     x0, [x19, #BI_USER_TTBR]
        bl      arm_user_switch
        // The identity mapping of the page is closed to EL0 in either root.
        user_denied     s1e0r, x4, FAULT_PERMISSION, .Lgrant_bad
        cmp     x6, #GRANT_CLIENT
        b.ne    .Lgrant_client_absent
        user_maps       s1e0w, x3, x4, .Lgrant_bad
        and     x9, x9, #0xfffffffff000 // PAR.PA
        str     x9, [x19, #BI_GRANT_CLIENT]
        b       .Lgrant_service
.Lgrant_client_absent:
        user_denied     s1e0r, x3, FAULT_TRANSLATION, .Lgrant_bad

.Lgrant_service:
        ldr     x0, [x19, #BI_USER_TTBR + 8]
        bl      arm_user_switch
        user_denied     s1e0r, x4, FAULT_PERMISSION, .Lgrant_bad
        cmp     x6, #GRANT_SERVICE
        b.ne    .Lgrant_service_absent
        user_maps       s1e0r, x3, x4, .Lgrant_bad
        and     x5, x9, #0xfffffffff000
        user_denied     s1e0w, x3, FAULT_PERMISSION, .Lgrant_bad
        str     x5, [x19, #BI_GRANT_SERVICE]
        b       .Lgrant_verified
.Lgrant_service_absent:
        user_denied     s1e0r, x3, FAULT_TRANSLATION, .Lgrant_bad

.Lgrant_verified:
        mov     x9, #GRANT_EVIDENCE
        lsl     x10, x6, #2
        lsr     x9, x9, x10
        and     x9, x9, #0xf
        ldr     x10, [x19, #BI_GRANT_SEEN]
        orr     x10, x10, x9
        str     x10, [x19, #BI_GRANT_SEEN]
        mov     x0, #1
        ret     x7
.Lgrant_bad:
        mov     x0, #0
        ret     x7
        .size   user_grant_check, . - user_grant_check

// x0 = arm_user_prepare(x0 = bootInfo, x1 = text start, x2 = text end)
//
// Returns 1, or 0 on failure, always on the kernel root. Call once, after
// arm_memory, on the boot CPU with DAIF masked and before SMP: the I-cache and
// TLB maintenance is local. bootInfo and the text bounds are page aligned.
// The client source is already set; arm_user_tables publishes the service source.
        .global arm_user_prepare
        .type   arm_user_prepare, %function
        .balign 4
arm_user_prepare:
        stp     x29, x30, [sp, #-32]!
        mov     x29, sp
        stp     x19, x20, [sp, #16]

        mov     x19, x0                 // bootInfo
        sub     x20, x2, x1             // text length
        bl      arm_user_tables
        cbz     x0, .Luser_return       // no switch has happened yet

        // Until the final grant check, calls clobber only x30: x2-x10 are free.
        // x2 = bootInfo + 8 * task; eor with 8 selects the other task.

        // Clean every executable copy to the point of unification.
        mrs     x9, ctr_el0
        ubfx    x9, x9, #16, #4         // DminLine = log2(words per line)
        mov     x10, #4
        lsl     x9, x10, x9
        mov     x2, x19
.Lclean_task:
        ldr     x3, [x2, #BI_USER_TEXT]
        add     x4, x3, x20
        clean_range     x3, x4, x9
        ldr     x3, [x2, #BI_MANAGED_IMAGE]
        add     x4, x3, #IMAGE_TEXT_PAGES, lsl #12
        clean_range     x3, x4, x9
        eor     x2, x2, #8
        cmp     x2, x19
        b.ne    .Lclean_task

        dsb     ish                     // complete the cleans and table writes
        ic      iallu                   // all aliases, unlike ic ivau
        tlbi    vmalle1                 // every ASID, once, before first use
        dsb     ish
        isb

        // Targeted SMP ASID shootdowns for ASID 1 (client) and ASID 2 (service).
        mov     x0, #1
        bl      arm_tlbi_asid
        mov     x0, #2
        bl      arm_tlbi_asid
        ldr     x9, [x19, #BI_ASID_TLBI]
        add     x9, x9, #2
        str     x9, [x19, #BI_ASID_TLBI]

        // Ask the hardware walker about each task as EL0. User addresses are
        // never dereferenced here, so PAN does not matter.
.Lcheck_task:
        ldr     x0, [x2, #BI_USER_TTBR]
        bl      arm_user_switch
        movz    x8, #USER_BASE_HI, lsl #32

        mov     x3, x8                  // text: every page, read-only
        ldr     x4, [x2, #BI_USER_TEXT]
        add     x5, x8, x20
        user_range_ro   x3, x5, x4

        add     x3, x8, #DATA_PAGE, lsl #12
        ldr     x4, [x2, #BI_USER_DATA]
        user_maps       s1e0w, x3, x4
        ldr     x5, [x4]                // sentinel, through the identity map
        sub     x6, x2, x19
        lsr     x6, x6, #3
        add     x6, x6, #1              // task 0 holds 1, task 1 holds 2
        cmp     x5, x6
        b.ne    .Luser_bad

        add     x3, x8, #STACK_PAGE, lsl #12
        add     x5, x8, #STACK_HI_GUARD, lsl #12
.Lcheck_stack:
        user_allowed    s1e0w, x3
        add     x3, x3, #0x1000
        cmp     x3, x5
        b.lo    .Lcheck_stack

        user_denied     s1e0r, x5, FAULT_TRANSLATION
        add     x3, x8, #STACK_LO_GUARD, lsl #12
        user_denied     s1e0r, x3, FAULT_TRANSLATION
        add     x3, x8, #TEXT_GUARD_PAGE, lsl #12
        user_denied     s1e0r, x3, FAULT_TRANSLATION

        // Managed image: every page, between its guards.
        add     x3, x8, #IMAGE_LO_GUARD, lsl #12
        user_denied     s1e0r, x3, FAULT_TRANSLATION
        add     x3, x8, #IMAGE_PAGE, lsl #12
        ldr     x4, [x2, #BI_MANAGED_IMAGE]
        add     x5, x8, #IMAGE_DATA_PAGE, lsl #12
        user_range_ro   x3, x5, x4      // leaves x3 and x4 at the data page
        add     x5, x8, #IMAGE_HI_GUARD, lsl #12
        user_range_rw   x3, x5, x4
        user_denied     s1e0r, x5, FAULT_TRANSLATION

        // Managed heap and stack: every page, between their guards.
        add     x3, x8, #WINDOW_LO_GUARD, lsl #12
        user_denied     s1e0r, x3, FAULT_TRANSLATION
        add     x3, x8, #WINDOW_PAGE, lsl #12
        ldr     x4, [x2, #BI_MANAGED_WINDOW]
        user_maps       s1e0w, x3, x4
        and     x9, x9, #0xfffffffff000 // PAR.PA
        str     x9, [x2, #BI_MANAGED_SEEN]
        add     x5, x8, #WINDOW_HI_GUARD, lsl #12
        user_range_rw   x3, x5, x4
        user_denied     s1e0r, x5, FAULT_TRANSLATION

        // Kernel mappings are present in this root but closed to EL0.
        user_denied     s1e0r, x19, FAULT_PERMISSION
        ldr     x3, [x19, #BI_UART]
        user_denied     s1e0r, x3, FAULT_PERMISSION

        // Upper-half TTBR1_EL1 kernel VA is readable by EL1 and closed to EL0 while TTBR0 is active.
        orr     x3, x19, #0xffffff8000000000
        user_denied     s1e0r, x3, FAULT_PERMISSION
        at      s1e1r, x3
        isb
        mrs     x9, par_el1
        tbnz    x9, #0, .Luser_bad
        ubfx    x10, x9, #12, #36
        cmp     x10, x19, lsr #12
        b.ne    .Luser_bad

        // So are the identity mappings of both managed sources, both copies and
        // both windows, whose fields are consecutive.
        add     x5, x19, #BI_MANAGED_SOURCE
        add     x6, x19, #BI_MANAGED_SEEN
.Lcheck_alias:
        ldr     x3, [x5], #8
        user_denied     s1e0r, x3, FAULT_PERMISSION
        cmp     x5, x6
        b.lo    .Lcheck_alias

        eor     x2, x2, #8              // the peer, also the next task
        ldr     x3, [x2, #BI_USER_DATA]
        user_denied     s1e0r, x3, FAULT_PERMISSION

        cmp     x2, x19
        b.ne    .Lcheck_task

        // The walker's windows do not overlap: the service's is the higher one.
        ldr     x9, [x19, #BI_MANAGED_SEEN]
        ldr     x10, [x19, #BI_MANAGED_SEEN + 8]
        sub     x10, x10, x9
        cmp     x10, #WINDOW_PAGES, lsl #12
        b.lt    .Luser_bad

        // The grant page starts out with the client.
        ldr     x9, [x19, #BI_GRANT_STATE]
        cmp     x9, #GRANT_CLIENT
        b.ne    .Luser_bad
        bl      user_grant_check
        mov     x20, x0
        b       .Luser_restore
.Luser_bad:
        mov     x20, #0
.Luser_restore:
        ldr     x0, [x19, #BI_KERNEL_ROOT]
        bl      arm_user_switch
        mov     x0, x20
.Luser_return:
        ldp     x19, x20, [sp, #16]
        ldp     x29, x30, [sp], #32
        ret
        .size   arm_user_prepare, . - arm_user_prepare

// x0 = arm_user_page_commit(x0 = bootInfo)
//
// Moves the grant page to BI_GRANT_WANTED. Returns 1 once the hardware walker
// confirms that state, or 0 if any step or check failed, in which case no task
// may run again. Call on the boot CPU with DAIF masked, on any root: the
// caller's TTBR0 is restored on every return.
//
// arm_user_page_step (F#) makes or breaks at most one leaf per call and never
// rewrites a valid one. It returns 2 after a change, 1 if there was nothing to
// do and 0 on error. Each change is invalidated everywhere and verified before
// the next, so the old owner has lost the page before the new one gets it.
        .global arm_user_page_commit
        .type   arm_user_page_commit, %function
        .balign 4
arm_user_page_commit:
        stp     x29, x30, [sp, #-48]!
        mov     x29, sp
        stp     x19, x20, [sp, #16]
        str     x21, [sp, #32]

        mov     x19, x0                 // bootInfo
        mrs     x20, ttbr0_el1          // kernel or user root
.Lcommit_step:
        mov     x0, x19                 // any root will do: all map the kernel
        bl      arm_user_page_step
        mov     x21, x0
        cmp     x21, #1
        b.eq    .Lcommit_check          // no change to publish
        cmp     x21, #2
        b.ne    .Lcommit_bad

        movz    x9, #USER_BASE_HI, lsl #32
        add     x9, x9, #GRANT_PAGE, lsl #12
        lsr     x9, x9, #12             // TLBI operand: VA[55:12]
        dsb     ishst                   // the leaf write, before the TLBI
        tlbi    vaae1is, x9             // both ASIDs, every CPU
        dsb     ish
        isb

.Lcommit_check:
        bl      user_grant_check
        cbz     x0, .Lcommit_bad
        ldr     x9, [x19, #BI_GRANT_STATE]
        ldr     x10, [x19, #BI_GRANT_WANTED]
        cmp     x9, x10
        b.eq    .Lcommit_done
        cmp     x21, #2                 // go on only if this step made progress
        b.eq    .Lcommit_step
.Lcommit_bad:
        mov     x21, #0
        b       .Lcommit_restore
.Lcommit_done:
        mov     x21, #1
.Lcommit_restore:
        mov     x0, x20
        bl      arm_user_switch
        mov     x0, x21
        ldr     x21, [sp, #32]
        ldp     x19, x20, [sp, #16]
        ldp     x29, x30, [sp], #48
        ret
        .size   arm_user_page_commit, . - arm_user_page_commit
