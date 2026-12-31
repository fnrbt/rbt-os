// AArch64 EL1 stage-1 MMU bring-up. Table contents and page allocation are F#
// policy (arm_memory_prepare / arm_memory_check); only the system-register,
// barrier and address-translation work lives here.

        // MAIR: attr0 = Normal WBWA (0xff), attr1 = Device-nGnRnE (0x00), attr2 = Normal Non-Cacheable (0x44).
        .equ    MAIR_VALUE, 0x4400ff

        // TCR low word: T0SZ=T1SZ=25 (39-bit VA, walk starts at L1), both TTBR0 and TTBR1 walks
        // Inner Shareable WBWA, TG0=TG1=4K, EPD1=0 (TTBR1 enabled for upper-half kernel VA), A1=0.
        // High word: IPS from select_ips, no top-byte-ignore.
        .equ    TCR_LO, 0xb5193519

        // Boot info HAL / TTBR1 evidence fields.
        .equ    BI_HAL_GRANULE, 0xd20
        .equ    BI_HAL_TCR,     0xd28
        .equ    BI_HAL_TTBR1,   0xd30
        .equ    BI_HAL_TTBR1_PA, 0xd38

        // SCTLR: M (0), C (2), I (12), WXN (19).
        .equ    SCTLR_ON, 0x81005

        // PAR_EL1.FST[5:2]: fault class without the level.
        .equ    FAULT_TRANSLATION, 1
        .equ    FAULT_PERMISSION, 3

        .text

// \ips = min(PARange, 2): 0 = 32, 1 = 36, 2 = 40 PA bits. Branches to \reject
// without 4K granule support or for a reserved PARange. Clobbers \tmp, flags.
        .macro  select_ips ips, tmp, reject
        mrs     \ips, id_aa64mmfr0_el1
        tbnz    \ips, #31, \reject      // TGran4 is signed: negative = no 4K
        and     \ips, \ips, #0xf        // PARange
        cmp     \ips, #7
        b.hi    \reject
        mov     \tmp, #2
        cmp     \ips, \tmp
        csel    \ips, \ips, \tmp, lo
        .endm

// x0 = arm_mmu_enable(x0 = physical L1 root): 1 on success, 0 if rejected.
//
// Runs on any CPU at EL1 with M=C=0, from identity-mapped text. Uses no stack
// or memory and clobbers only x0, x9-x11 and flags. All checks precede the
// first register write, so a rejected call changes nothing.
        .global arm_mmu_enable
        .type   arm_mmu_enable, %function
        .balign 4
arm_mmu_enable:
        cbz     x0, .Lreject
        tst     x0, #0xfff              // root must be 4K aligned...
        b.ne    .Lreject

        select_ips x10, x9, .Lreject    // x10 = IPS until TCR_EL1 is written
        lsl     x9, x10, #2
        add     x9, x9, #32             // PA bits = 32 + 4 * IPS
        lsrv    x9, x0, x9              // ...and within the selected PA space
        cbnz    x9, .Lreject

        mrs     x11, sctlr_el1
        tbnz    x11, #0, .Lreject       // never replace a live translation
        tbnz    x11, #2, .Lreject

        dsb     sy                      // complete table writes made uncached
        mov     x9, #(MAIR_VALUE & 0xffff)
        movk    x9, #(MAIR_VALUE >> 16), lsl #16
        msr     mair_el1, x9
        movz    x9, #(TCR_LO & 0xffff)
        movk    x9, #(TCR_LO >> 16), lsl #16
        orr     x9, x9, x10, lsl #32    // TCR_EL1.IPS
        // Align TCR_EL1.AS (bit 36) with hardware ID_AA64MMFR0_EL1.ASIDBits [7:4]:
        // enable 16-bit ASIDs (AS=1) whenever hardware reports ASIDBits == 2.
        mrs     x10, id_aa64mmfr0_el1
        ubfx    x10, x10, #4, #4
        cmp     x10, #2
        b.ne    1f
        orr     x9, x9, #(1 << 36)      // TCR_EL1.AS = 1 (16-bit ASIDs)
1:      msr     tcr_el1, x9
        msr     ttbr0_el1, x0           // ASID 0, CnP 0
        msr     ttbr1_el1, x0           // upper-half kernel VA (0xFFFFFF8000000000 + PA)
        isb

        tlbi    vmalle1                 // this CPU only, hence dsb nsh
        ic      iallu
        dsb     nsh
        isb

        movz    w9, #(SCTLR_ON & 0xffff)
        movk    w9, #(SCTLR_ON >> 16), lsl #16
        orr     x11, x11, x9            // keep every other bit as found
        msr     sctlr_el1, x11
        isb                             // next fetch is translated

        mov     x0, #1
        ret
.Lreject:
        mov     x0, #0
        ret
        .size   arm_mmu_enable, . - arm_mmu_enable

// Discard cache lines over [x0, x1). Memory written with the MMU off bypasses
// the caches, so lines left by the loader would be stale once C is set.
// Clobbers x0, x9, x10.
        .type   inval_dcache, %function
inval_dcache:
        mrs     x9, ctr_el0
        ubfx    x9, x9, #16, #4         // DminLine = log2(words per line)
        mov     x10, #4
        lsl     x9, x10, x9
1:      cmp     x0, x1
        b.hs    2f
        dc      ivac, x0
        add     x0, x0, x9
        b       1b
2:      dsb     sy
        ret
        .size   inval_dcache, . - inval_dcache

// Runtime non-coherent DMA cache maintenance (ARMv8-A CTR_EL0.DminLine).
// All three routines take x0 = base VA, x1 = byte length, honor DminLine,
// align down to cache line start, and finish with `dsb sy`.

// arm_dcache_clean(x0 = start, x1 = size): DC CVAC + DSB SY (CPU -> DMA device).
        .global arm_dcache_clean
        .type   arm_dcache_clean, %function
        .balign 4
arm_dcache_clean:
        cbz     x1, .Lclean_done
        mrs     x9, ctr_el0
        ubfx    x9, x9, #16, #4
        mov     x10, #4
        lsl     x9, x10, x9             // line size in bytes
        sub     x10, x9, #1
        add     x1, x0, x1              // end address
        bic     x0, x0, x10             // align start down to line boundary
1:      cmp     x0, x1
        b.hs    .Lclean_done
        dc      cvac, x0
        add     x0, x0, x9
        b       1b
.Lclean_done:
        dsb     sy
        ret
        .size   arm_dcache_clean, . - arm_dcache_clean

// arm_dcache_inval(x0 = start, x1 = size): DC IVAC (CIVAC on unaligned edges) + DSB SY (DMA device -> CPU).
        .global arm_dcache_inval
        .type   arm_dcache_inval, %function
        .balign 4
arm_dcache_inval:
        cbz     x1, .Linval_done
        mrs     x9, ctr_el0
        ubfx    x9, x9, #16, #4
        mov     x10, #4
        lsl     x9, x10, x9
        sub     x10, x9, #1
        add     x1, x0, x1              // end
        tst     x0, x10
        b.eq    1f
        bic     x0, x0, x10
        dc      civac, x0               // preserve adjacent dirty bytes in unaligned leading line
        add     x0, x0, x9
1:      cmp     x0, x1
        b.hs    .Linval_done
        add     x11, x0, x9
        cmp     x11, x1
        b.hi    2f
        dc      ivac, x0
        mov     x0, x11
        b       1b
2:      dc      civac, x0               // preserve adjacent dirty bytes in unaligned trailing line
.Linval_done:
        dsb     sy
        ret
        .size   arm_dcache_inval, . - arm_dcache_inval

// arm_dcache_clean_inval(x0 = start, x1 = size): DC CIVAC + DSB SY (bidirectional DMA).
        .global arm_dcache_clean_inval
        .type   arm_dcache_clean_inval, %function
        .balign 4
arm_dcache_clean_inval:
        cbz     x1, .Lcivac_done
        mrs     x9, ctr_el0
        ubfx    x9, x9, #16, #4
        mov     x10, #4
        lsl     x9, x10, x9
        sub     x10, x9, #1
        add     x1, x0, x1
        bic     x0, x0, x10
1:      cmp     x0, x1
        b.hs    .Lcivac_done
        dc      civac, x0
        add     x0, x0, x9
        b       1b
.Lcivac_done:
        dsb     sy
        ret
        .size   arm_dcache_clean_inval, . - arm_dcache_clean_inval

// Require \va to translate to itself as Normal WB for the given access.
// Failure reports \stage (x1) with the raw PAR_EL1 (x9).
        .macro  require_wb op, va, stage
        mov     x1, #\stage
        at      \op, \va
        isb
        mrs     x9, par_el1
        tbnz    x9, #0, .Lfail_par      // PAR.F
        lsr     x10, x9, #56            // PAR.ATTR
        cmp     x10, #0xff
        b.ne    .Lfail_par
        eor     x10, x9, \va            // PAR.PA[47:12] == VA[47:12]
        ubfx    x10, x10, #12, #36
        cbnz    x10, .Lfail_par
        .endm

// Require the given access to \va to fault with \class, at any level.
        .macro  require_fault op, va, class, stage
        mov     x1, #\stage
        at      \op, \va
        isb
        mrs     x9, par_el1
        tbz     x9, #0, .Lfail_par
        ubfx    x10, x9, #3, #4         // PAR.FST[5:2]
        cmp     x10, #\class
        b.ne    .Lfail_par
        .endm

// x0 = arm_memory(x0 = dtb, x1 = bootInfo, x2 = _start, x3 = image_end,
//                 x4 = data_start, x5 = allocatorState)
//
// Returns the scratch base, or 0 on failure. bootInfo and allocatorState are
// 4K pages; the image bounds and data_start are page aligned, and both pages and
// the stack are in [data_start, image_end). A failure after arm_mmu_enable returns with the
// MMU on, which is safe because the map is identity.
        .global arm_memory
        .type   arm_memory, %function
        .balign 4
arm_memory:
        stp     x29, x30, [sp, #-80]!
        mov     x29, sp
        stp     x19, x20, [sp, #16]
        stp     x21, x22, [sp, #32]
        stp     x23, x24, [sp, #48]
        str     x25, [sp, #64]

        mov     x19, x1                 // bootInfo
        mov     x20, x2                 // _start
        mov     x21, x4                 // data_start
        mov     x22, x5                 // allocatorState
        mov     x24, x3                 // image_end
        mov     x25, x0                 // dtb, for the prepare failure report

        mov     x1, x0                  // dtb
        mov     x0, x22
        mov     x3, x21                 // x2 is still _start
        mov     x4, x24
        select_ips x5, x9, .Lfail_ips   // allocatorState is already in x22
        bl      arm_memory_prepare
        cbz     x0, .Lfail_prepare
        mov     x23, x0                 // TTBR0 root

        // No stores may occur between here and C=1.
        dsb     sy                      // complete prepare's uncached writes
        mov     x0, x21                 // .data, .bss and this stack
        mov     x1, x24
        bl      inval_dcache

        // Table pages can be anywhere in RAM, so walk them. The loads bypass the
        // caches, and inval_dcache leaves x2-x8 alone and ends with dsb sy.
        mov     x0, x23
        add     x1, x23, #0x1000
        bl      inval_dcache
        mov     x2, x23                 // L1 cursor
.Lwalk_l1:
        ldr     x3, [x2], #8
        and     x4, x3, #3
        cmp     x4, #3                  // table?
        b.ne    .Lnext_l1
        and     x3, x3, #0xfffffffff000 // L2 cursor
        mov     x0, x3
        add     x1, x3, #0x1000
        bl      inval_dcache
.Lwalk_l2:
        ldr     x5, [x3], #8
        and     x4, x5, #3
        cmp     x4, #3                  // table, not a 2 MiB block?
        b.ne    .Lnext_l2
        and     x0, x5, #0xfffffffff000 // L3: its entries are pages, stop here
        add     x1, x0, #0x1000
        bl      inval_dcache
.Lnext_l2:
        tst     x3, #0xfff              // end of the 4K table?
        b.ne    .Lwalk_l2
.Lnext_l1:
        tst     x2, #0xfff
        b.ne    .Lwalk_l1

        mov     x0, x23
        bl      arm_mmu_enable
        cbz     x0, .Lfail_enable

        mrs     x25, sctlr_el1          // confirm all four enables stuck
        movz    w9, #(SCTLR_ON & 0xffff)
        movk    w9, #(SCTLR_ON >> 16), lsl #16
        and     x10, x25, x9
        cmp     x10, x9
        b.ne    .Lfail_sctlr

        // Ask the hardware walker, without risking an exception.
        require_wb      s1e1r, x20, 0x8105                      // text readable
        require_fault   s1e1w, x20, FAULT_PERMISSION, 0x8106    // but not writable
        require_wb      s1e1w, x21, 0x8107                      // data writable
        require_fault   s1e1r, xzr, FAULT_TRANSLATION, 0x8108   // null unmapped

        // Verify TTBR1_EL1 upper-half kernel VA (0xFFFFFF8000000000 + _start):
        // EL1 readable -> PA == _start, EL1 write -> permission fault, EL0 read -> permission fault.
        orr     x11, x20, #0xffffff8000000000
        mov     x1, #0x810a
        at      s1e1r, x11
        isb
        mrs     x9, par_el1
        tbnz    x9, #0, .Lfail_par
        lsr     x10, x9, #56
        cmp     x10, #0xff
        b.ne    .Lfail_par
        eor     x10, x9, x20
        ubfx    x10, x10, #12, #36
        cbnz    x10, .Lfail_par
        and     x12, x9, #0xfffffffff000        // translated PA of upper-half _start
        require_fault   s1e1w, x11, FAULT_PERMISSION, 0x810b
        require_fault   s1e0r, x11, FAULT_PERMISSION, 0x810c

        mov     x9, #0x1000
        str     x9, [x19, #BI_HAL_GRANULE]
        mrs     x9, tcr_el1
        str     x9, [x19, #BI_HAL_TCR]
        mrs     x9, ttbr1_el1
        str     x9, [x19, #BI_HAL_TTBR1]
        str     x12, [x19, #BI_HAL_TTBR1_PA]

        mov     x0, x22
        mov     x1, x19
        bl      arm_memory_check        // also stores bootInfo+0x110
        cbz     x0, .Lfail_check

        stp     x23, x22, [x19, #0x100] // root, allocatorState
        str     x0, [x19, #0x118]       // scratch, also the return value
        str     x25, [x19, #0x120]      // SCTLR_EL1 readback
.Lreturn:
        ldr     x25, [sp, #64]
        ldp     x23, x24, [sp, #48]
        ldp     x21, x22, [sp, #32]
        ldp     x19, x20, [sp, #16]
        ldp     x29, x30, [sp], #80
        ret

        // Failures: arm_report(bootInfo, x1 = stage, x2 = raw value), return 0.
.Lfail_ips:                             // 0x8102 alone: rejected before prepare
        mov     x1, #0x8102
        mrs     x2, id_aa64mmfr0_el1
        b       .Lfail_report
.Lfail_prepare:
        mov     x1, #0x8101
        mov     x2, x25                 // dtb
        b       .Lfail_report
.Lfail_enable:                          // rejected: MMU and SCTLR_EL1 untouched
        mov     x0, x19
        mov     x1, #0x8102
        mrs     x2, id_aa64mmfr0_el1
        bl      arm_report
        mov     x1, #0x8103
        mrs     x2, sctlr_el1
        b       .Lfail_report
.Lfail_sctlr:
        mov     x1, #0x8104
        mov     x2, x25                 // SCTLR_EL1 readback
        b       .Lfail_report
.Lfail_check:
        mov     x1, #0x8109
        mov     x2, x23                 // TTBR0 root
        b       .Lfail_report
.Lfail_par:                             // x1 = stage, set by the probe
        mov     x2, x9                  // PAR_EL1
.Lfail_report:
        mov     x0, x19
        bl      arm_report
        mov     x0, #0
        b       .Lreturn
        .size   arm_memory, . - arm_memory
