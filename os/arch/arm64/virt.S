// arm64 Linux boot Image for QEMU `virt` & Apple Silicon: header, CPU setup,
// AAPCS64 HAL primitives table, and boot phases into the unified managed RBT-OS kernel.
// Entry state: x0 = device tree, MMU off, EL1. virt.ld links the image at its load address.
// The phases are AAPCS64 functions in other objects; the F# exports come from tools/osimg/arm64.fsx.

    .section .head.text, "ax", %progbits
    .global _start
_start:
    b       boot
    .long   0
    .quad   0                       // text_offset
    .quad   image_size              // from virt.ld; includes .bss and the stacks
    .quad   0x2                     // little-endian, 4 KiB pages, near the start of RAM
    .quad   0, 0, 0
    .long   0x644d5241              // "ARM\x64"
    .long   0

link_base:
    .quad   _start

// dst = address of sym, within 4 GiB of the PC
.macro lea dst, sym
    adrp    \dst, \sym
    add     \dst, \dst, :lo12:\sym
.endm

// Report the phase result in x0, or fail if it is zero (`bad` = le: zero or negative).
.macro check stage, bad=eq, report=arm_report
    mov     x1, #\stage
    cmp     x0, #0
    b.\bad  failed
    mov     x2, x0
    mov     x0, x20
    bl      \report                 // (boot info, stage, value), returns 0 on success
    cbnz    x0, park
.endm

// Across the phases: x19 = device tree, x20 = arm_boot_info, x21 = 16 MiB scratch,
// x22 = 1 if booted at EL2 with our nVHE hypervisor active, 0 if booted at EL1.
boot:
    msr     daifset, #0xf
    adr     x9, _start              // absolute addresses are only right at the linked base
    ldr     x10, link_base
    cmp     x9, x10
    b.ne    park

    mrs     x9, CurrentEL
    cmp     x9, #(2 << 2)
    b.eq    boot_from_el2
    cmp     x9, #(1 << 2)
    b.ne    park
    mov     x22, xzr                // entered at EL1 (e.g. Apple HVF / QEMU without virtualization=on)
    b       el1_boot_continue

boot_from_el2:
    bl      el2_hv_boot_init        // installs VBAR_EL2, HCR_EL2.RW=1, ICC_SRE_EL2, sets x22=1, ERETs here at EL1

el1_boot_continue:
    msr     spsel, #1
    lea     x9, arm_vectors
    msr     vbar_el1, x9
    mrs     x9, cpacr_el1
    orr     x9, x9, #(3 << 20)      // FPEN: no FP/SIMD traps
    msr     cpacr_el1, x9
    isb

    lea     x9, bss_start           // both ends are page aligned
    lea     x10, image_end
1:  cmp     x9, x10
    b.hs    2f
    stp     xzr, xzr, [x9], #16
    b       1b
2:
    // Record EL2 hypervisor ownership now that .bss is zeroed
    lea     x9, el2_hv_active
    str     x22, [x9]
    lea     x9, boot_stack_top
    mov     sp, x9
    mov     x29, xzr
    mov     x30, xzr
    mov     x19, x0
    lea     x20, arm_boot_info
    str     x22, [x20, #0xeb8]      // arm_boot_info + 0xEB8: EL2 hypervisor active flag (1 or 0)

    mov     x1, x20
    bl      arm_boot                // (dtb, info), returns 0 on success and prints its own line
    cbnz    x0, park

    mov     x0, x19                 // 1: memory; turns the MMU on, returns the scratch base
    mov     x1, x20
    lea     x2, _start
    lea     x3, image_end
    lea     x4, data_start
    lea     x5, memory_state
    bl      arm_memory
    mov     x21, x0
    check   1
    mov     x9, #0x600000           // then [6, 7) MiB worker heap, [7, 8) MiB worker stack
    stp     x21, x9, [x20, #0x90]   // runtime window: the first 6 MiB of scratch

    // Publish compile-time ARM64 HAL dispatch table + boot pointers into arm_boot_info (+0xE80..)
    lea     x9, arm_hal_ops
    str     x9, [x20, #0xe80]
    lea     x9, memory_state
    str     x9, [x20, #0xe88]
    str     x21, [x20, #0xe90]
    str     xzr, [x20, #0xe98]
    lea     x9, arm_el1_irq_state
    str     x9, [x20, #0xea0]
    // Publish actor directory for os/rt_heap.fs (rtActorOpen) at arm_boot_info + 0xA0
    lea     x9, arm_actor_directory
    str     x9, [x20, #0xa0]

    // Publish initial ARM64 Generic Timer frequency & boot counter
    mrs     x9, cntfrq_el0
    str     x9, [x20, #0xe10]
    isb
    mrs     x9, cntvct_el0
    str     x9, [x20, #0xe18]
    str     x9, [x20, #0xe20]

    lea     x9, arm_user_managed_image      // from tools/osimg/arm64.fsx; page aligned
    str     x9, [x20, #0x900]
    add     x9, x9, #10, lsl #12    // the two words after its 10 pages
    ldp     x10, x11, [x9]          // text end offset, program text length
    str     x10, [x20, #0x938]
    str     x11, [x20, #0x940]

// One bounded user session. The same dispatcher is invoked again only after
// the first session has returned to the boot root and F# has reclaimed it.
.macro user_session
    mov     x0, x20                 // 8: user program; returns 1, or 0 on failure
    lea     x1, arm_user_start      // physical too: the image is identity mapped
    lea     x2, arm_user_end
    bl      arm_user_prepare
    mov     x1, #8
    cbz     x0, failed              // success prints nothing here

    mov     x0, x20                 // 9: scalar IPC endpoint; returns 1, or 0 on failure
    lea     x1, endpoint_state
    bl      arm_ipc_launch
    mov     x1, #9
    cbz     x0, failed              // success prints nothing here

    mov     x0, x19                 // 2: interrupts; returns the tick count once the EL0 client
    mov     x1, x20                 // and service have both exited normally, or 0 on failure
    bl      arm_interrupt
    check   2, eq, arm_finish_users
.endm

    user_session
    user_session

    mov     x0, x19                 // 3: other CPUs; returns 1 + their sum
    mov     x1, x20
    bl      arm_smp
    check   3

    mov     x0, x19                 // Check if Apple Silicon M1-M3 SoC (AIC + ANS2 NVMe)
    bl      arm_is_apple_soc
    cbnz    x0, apple_soc_boot

    mov     x0, x19                 // Check if unified desktop/kernel mode (rbt.desktop=1|2)
    bl      arm_desktop_mode
    cbnz    x0, desktop_boot

    mov     x0, x19                 // 5: block device, scratch + 8 MiB
    add     x1, x21, #0x800, lsl #12
    bl      arm_block
    check   5

    mov     x0, x19                 // 6: network, scratch + 9 MiB
    add     x1, x21, #0x900, lsl #12
    bl      arm_network
    check   6

    mov     x0, x19                 // 7: display, scratch + 10 MiB
    add     x1, x21, #0xa00, lsl #12
    bl      arm_display
    check   7

    mov     x0, x19                 // 10: PCIe ECAM + VirtIO-input, scratch + 15 MiB
    mov     x1, x20
    add     x2, x21, #0xf00, lsl #12
    bl      arm_pcie_input
    check   10
    b       power_off

desktop_boot:
    str     x0, [x20, #0xe98]       // Save desktop_mode (1, 2, or 3 = headless HV kernel)
    cmp     x0, #3
    b.eq    desktop_skip_pcie

    mov     x0, x19                 // 10: PCIe ECAM scan + BAR assignment for VirtIO-GPU/Input, scratch + 15 MiB
    mov     x1, x20
    add     x2, x21, #0xf00, lsl #12
    bl      arm_pcie_input
    check   10

desktop_skip_pcie:

    // Allocate a 64 MiB contiguous PID-0 boot heap window for the unified shared RBT-OS kernel
    // (16384 pages = 0x4000000 bytes; falls back to 32 MiB on smaller RAM configs).
    lea     x0, memory_state
    mov     x1, #16384
    bl      arm_pages_bridge_alloc
    mov     x9, #0x4000000
    cbnz    x0, desktop_heap_ok
    lea     x0, memory_state
    mov     x1, #8192
    bl      arm_pages_bridge_alloc
    mov     x9, #0x2000000
    mov     x1, #11
    cbz     x0, failed
desktop_heap_ok:
    stp     x0, x9, [x20, #0x90]    // Set PID-0 boot runtime heap window

    // Export all remaining free RAM runs from ArmPages as EFI memory descriptors
    // so shared os/rt_boot.fs + os/page.fs (pageInit) owns physical memory identically to x86_64!
    lea     x0, memory_state
    mov     x1, x20
    lea     x2, arm_efi_memmap
    lea     x3, _start
    lea     x4, image_end
    bl      arm_export_efi_memmap
    mov     x1, #11
    cbz     x0, failed

    // Refresh Generic Timer boot counter right before entering shared os/kernel.fs
    mrs     x9, cntfrq_el0
    str     x9, [x20, #0xe10]
    isb
    mrs     x9, cntvct_el0
    str     x9, [x20, #0xe20]

    // Clear SCTLR_EL1.WXN (bit 19) now that early W^X ABT checks have passed, so the
    // shared kernel's executable stub arena (whose PTEs have PXN cleared via makeRangeExecArch)
    // can run while all other RAM pages retain PXN=1.
    mrs     x9, sctlr_el1
    bic     x9, x9, #(1 << 19)
    msr     sctlr_el1, x9
    tlbi    vmalle1is
    dsb     sy
    isb

    // Enter the REAL unified shared RBT-OS kernel (os/kernel.fs main -> gpu_main -> gpu_comp -> OsPanel -> DesktopHome)!
    mov     x0, x20
    lea     x1, arm_runtime_main
    bl      rt_kernel_start
    b       power_off

apple_soc_boot:
    mov     x0, x19                 // 12: Apple Silicon M1-M3 bare-metal DART/RTKit/SART/ANS2/FB/SMC
    mov     x1, x20
    add     x2, x21, #0x800, lsl #12
    bl      arm_apple_soc
    check   12

    mov     x0, x19                 // Clean power-off via Apple SMC (MBSE = off1)
    bl      arm_apple_power_off
    b       park

power_off:
    mov     w0, #0x0008             // PSCI SYSTEM_OFF = 0x84000008
    movk    w0, #0x8400, lsl #16
    hvc     #0
    b       park

failed:                             // x0 = value, x1 = stage
    mov     x2, x0
    orr     x1, x1, #0x80
    mov     x0, x20
    bl      arm_report
park:
    wfe
    b       park

// ============================================================================
// AAPCS64 HAL Primitives (called by os/arch/arm64/{hw,mmu,irq,cpu}.fs)
// ============================================================================

arm_hal_rd_cntvct:
    isb
    mrs     x0, cntvct_el0
    ret

arm_hal_rd_cntfrq:
    mrs     x0, cntfrq_el0
    ret

arm_hal_irq_disable:
    msr     daifset, #2
    mov     x0, xzr
    ret

arm_hal_irq_enable:
    msr     daifclr, #2
    mov     x0, xzr
    ret

arm_hal_irq_save:
    mrs     x9, daif
    msr     daifset, #2
    ubfx    x9, x9, #7, #1          // bit 7 = I mask (1 = masked, 0 = enabled)
    eor     x0, x9, #1              // return 1 if interrupts were enabled
    ret

arm_hal_irq_restore:
    cbz     x0, 1f
    msr     daifclr, #2
    mov     x0, xzr
    ret
1:  msr     daifset, #2
    mov     x0, xzr
    ret

arm_hal_wfi:
    wfi
    mov     x0, xzr
    ret

arm_hal_dsb_sy:
    dsb     sy
    mov     x0, xzr
    ret

arm_hal_isb:
    isb
    mov     x0, xzr
    ret

arm_hal_dc_cvac:
    dc      cvac, x0
    dsb     ish
    mov     x0, xzr
    ret

arm_hal_dc_ivac:
    dc      ivac, x0
    dsb     ish
    mov     x0, xzr
    ret

arm_hal_dc_civac:
    dc      civac, x0
    dsb     ish
    mov     x0, xzr
    ret

arm_hal_rd_mpidr:
    mrs     x0, mpidr_el1
    ret

arm_hal_rd_midr:
    mrs     x0, midr_el1
    ret

arm_hal_rd_tpidr:
    mrs     x0, tpidr_el1
    ret

arm_hal_wr_tpidr:
    msr     tpidr_el1, x0
    mov     x0, xzr
    ret

arm_hal_rd_ttbr0:
    mrs     x0, ttbr0_el1
    ret

arm_hal_wr_ttbr0:
    msr     ttbr0_el1, x0
    isb
    mov     x0, xzr
    ret

arm_hal_tlbi_va:                    // x0 = va, x1 = asid
    lsr     x9, x0, #12
    bfi     x9, x1, #48, #16
    dsb     ishst
    tlbi    vae1is, x9
    dsb     ish
    isb
    mov     x0, xzr
    ret

arm_hal_tlbi_all:
    dsb     ishst
    tlbi    vmalle1is
    dsb     ish
    isb
    mov     x0, xzr
    ret

arm_hal_timer_arm:                  // x0 = ticks
    msr     cntp_tval_el0, x0
    mov     x9, #1
    msr     cntp_ctl_el0, x9
    isb
    mov     x0, xzr
    ret

arm_hal_timer_stop:
    msr     cntp_ctl_el0, xzr
    isb
    mov     x0, xzr
    ret

arm_hal_send_sgi:                   // x0 = targetCpu (0..15), x1 = intid (0..15)
    mov     x9, #1
    lsl     x9, x9, x0
    and     x1, x1, #15
    lsl     x1, x1, #24
    orr     x9, x9, x1
    msr     icc_sgi1r_el1, x9
    isb
    mov     x0, #1
    ret

arm_hal_psci_cpu_on:                // x0 = mpidr, x1 = entry, x2 = arg
    mov     x3, x2
    mov     x2, x1
    mov     x1, x0
    mov     w0, #0x0003             // PSCI CPU_ON_64 = 0xC4000003
    movk    w0, #0xC400, lsl #16
    hvc     #0
    cmp     x0, #0
    cset    x0, eq
    ret

arm_hal_pages_alloc:                // x0 = count -> phys
    mov     x1, x0
    lea     x0, memory_state
    b       arm_pages_bridge_alloc

arm_hal_pages_free:                 // x0 = phys, x1 = count -> 1/0
    mov     x2, x1
    mov     x1, x0
    lea     x0, memory_state
    b       arm_pages_bridge_free

arm_hal_gpu_flush:
    mov     x0, xzr
    ret

arm_hal_input_poll:
    mov     x0, xzr
    ret

arm_hal_uart_try_get:
    mov     x0, #0x100
    ret

arm_hal_power_off:
    b       power_off

arm_hal_icache_sync:                // x0 = addr (clean 2 cache lines covering up to 64B unaligned stub)
    dc      cvau, x0
    add     x9, x0, #64
    dc      cvau, x9
    dsb     ish
    ic      ialluis
    dsb     ish
    isb
    mov     x0, xzr
    ret

arm_hal_icache_sync_range:          // x0 = base, x1 = len (strict ARMv8 PoU D-cache clean + I-cache inval)
    cbz     x1, 3f
    add     x1, x0, x1
    bic     x9, x0, #63
1:  cmp     x9, x1
    b.hs    2f
    dc      cvau, x9
    add     x9, x9, #64
    b       1b
2:  dsb     ish
    bic     x9, x0, #63
4:  cmp     x9, x1
    b.hs    5f
    ic      ivau, x9
    add     x9, x9, #64
    b       4b
5:  dsb     ish
    isb
3:  mov     x0, xzr
    ret

arm_hal_idle_wfi:                   // atomic enable IRQ + WFI + mask IRQ
    msr     daifclr, #2
    isb
    wfi
    msr     daifset, #2
    isb
    mov     x0, xzr
    ret

arm_hal_rd_sp:
    mov     x0, sp
    ret

arm_hal_gic_el1_init:
    lea     x9, arm_boot_info
    ldr     x9, [x9, #0xd10]        // irqChipKind (2 = GICv3)
    cmp     x9, #2
    b.ne    1f
    mrs     x9, icc_sre_el1
    orr     x9, x9, #1
    msr     icc_sre_el1, x9
    isb
    mov     x9, #0xff
    msr     icc_pmr_el1, x9
    mrs     x9, icc_ctlr_el1
    bic     x9, x9, #2              // EOImode 0
    msr     icc_ctlr_el1, x9
    isb
    mov     x9, #1
    msr     icc_igrpen1_el1, x9
    isb
1:  mov     x0, #1
    ret

// Trigger a real hardware-isolated Ring-3 EL0 Client+Service session from the managed kernel!
// x0 = desktop challenge nonce; returns 1 on success, 0 on failure.
arm_hal_el0_session:
    stp     x29, x30, [sp, #-96]!
    mov     x29, sp
    stp     x19, x20, [sp, #16]
    stp     x21, x22, [sp, #32]
    stp     x23, x24, [sp, #48]
    stp     x25, x26, [sp, #64]
    stp     x27, x28, [sp, #80]

    lea     x20, arm_boot_info
    ldr     x19, [x20, #0]          // dtb
    str     x0, [x20, #0xe00]       // DesktopChallenge

    mov     x0, x20
    lea     x1, arm_user_start
    lea     x2, arm_user_end
    bl      arm_user_prepare
    cbz     x0, 1f

    mov     x0, x20
    lea     x1, endpoint_state
    bl      arm_ipc_launch
    cbz     x0, 1f

    mov     x0, x19
    mov     x1, x20
    bl      arm_interrupt
    cbz     x0, 1f

    mov     x2, x0
    mov     x1, #2
    mov     x0, x20
    bl      arm_finish_users
    cmp     x0, #0
    cset    x0, eq
    b       2f
1:  mov     x0, xzr
2:  ldp     x27, x28, [sp, #80]
    ldp     x25, x26, [sp, #64]
    ldp     x23, x24, [sp, #48]
    ldp     x21, x22, [sp, #32]
    ldp     x19, x20, [sp, #16]
    ldp     x29, x30, [sp], #96
    ret

    /* AAPCS64 d0[/d1] -> d0 bridges into pure-F# NoAllocSysV ArmLibm (int64 bit patterns). */
    .macro  RBT_LIBM1 name
    .global rbt_libm_\name
    .type   rbt_libm_\name, %function
rbt_libm_\name:
    stp     x29, x30, [sp, #-16]!
    fmov    x0, d0
    bl      arm_libm_\name
    fmov    d0, x0
    ldp     x29, x30, [sp], #16
    ret
    .endm

    .macro  RBT_LIBM2 name
    .global rbt_libm_\name
    .type   rbt_libm_\name, %function
rbt_libm_\name:
    stp     x29, x30, [sp, #-16]!
    fmov    x0, d0
    fmov    x1, d1
    bl      arm_libm_\name
    fmov    d0, x0
    ldp     x29, x30, [sp], #16
    ret
    .endm

    RBT_LIBM1 sin
    RBT_LIBM1 cos
    RBT_LIBM1 tan
    RBT_LIBM1 log
    RBT_LIBM1 log2
    RBT_LIBM1 log10
    RBT_LIBM1 exp
    RBT_LIBM1 cbrt
    RBT_LIBM2 pow
    RBT_LIBM1 atan
    RBT_LIBM2 atan2
    RBT_LIBM2 hypot
    RBT_LIBM1 asin
    RBT_LIBM1 acos
    RBT_LIBM1 sinh
    RBT_LIBM1 cosh
    RBT_LIBM1 tanh
    RBT_LIBM1 log1p
    RBT_LIBM1 expm1
    RBT_LIBM1 asinh
    RBT_LIBM1 acosh
    RBT_LIBM1 atanh

    .section .rodata, "a", %progbits
    .balign 8
arm_hal_ops:
    .quad   arm_hal_rd_cntvct       // 0
    .quad   arm_hal_rd_cntfrq       // 1
    .quad   arm_hal_irq_disable     // 2
    .quad   arm_hal_irq_enable      // 3
    .quad   arm_hal_irq_save        // 4
    .quad   arm_hal_irq_restore     // 5
    .quad   arm_hal_wfi             // 6
    .quad   arm_hal_dsb_sy          // 7
    .quad   arm_hal_isb             // 8
    .quad   arm_hal_dc_cvac         // 9
    .quad   arm_hal_dc_ivac         // 10
    .quad   arm_hal_dc_civac        // 11
    .quad   arm_hal_rd_mpidr        // 12
    .quad   arm_hal_rd_midr         // 13
    .quad   arm_hal_rd_tpidr        // 14
    .quad   arm_hal_wr_tpidr        // 15
    .quad   arm_hal_rd_ttbr0        // 16
    .quad   arm_hal_wr_ttbr0        // 17
    .quad   arm_hal_tlbi_va         // 18
    .quad   arm_hal_tlbi_all        // 19
    .quad   arm_hal_timer_arm       // 20
    .quad   arm_hal_timer_stop      // 21
    .quad   arm_hal_send_sgi        // 22
    .quad   arm_hal_psci_cpu_on     // 23
    .quad   arm_hal_pages_alloc     // 24
    .quad   arm_hal_pages_free      // 25
    .quad   arm_hal_el0_session     // 26
    .quad   arm_hal_gpu_flush       // 27
    .quad   arm_hal_input_poll      // 28
    .quad   arm_hal_uart_try_get    // 29
    .quad   arm_hal_power_off       // 30
    .quad   arm_hal_icache_sync     // 31
    .quad   arm_hal_idle_wfi        // 32
    .quad   arm_hal_rd_sp           // 33
    .quad   arm_hal_gic_el1_init    // 34
    .quad   arm_hv_el2_available    // 35
    .quad   arm_hv_ping             // 36
    .quad   arm_hv_vcpu_run         // 37
    .quad   arm_hv_tlbi_s2          // 38
    .quad   arm_hv_read_sysreg      // 39
    .quad   arm_hv_dcache_clean_range // 40
    .quad   arm_hv_dcache_inval_range // 41
    .quad   arm_hal_icache_sync_range // 42

    .bss
    .balign 4096
    .global arm_boot_info
arm_boot_info:                      // +0 dtb, +8 uart, +16 ram, +24 size, +32 cpus,
    .space  4096                    // +0x90 runtime window base, +0x98 its size,
                                    // +0x900 managed user image, +0x938 its text end offset,
                                    // +0x940 its program text length,
                                    // +0xE80 arm_hal_ops, +0xE88 memory_state, +0xE90 scratch,
                                    // +0xE98 desktop_mode, +0xEB0 gpu_bridge_state
endpoint_state:                     // supervisor only; arm_ipc_launch gets its address
    .space  4096
memory_state:
    .space  4096
arm_efi_memmap:
    .space  4096
arm_el1_irq_state:
    .space  4096
    .space  0x4000
    .global arm_task0_top
arm_task0_top:
    .space  0x4000
    .global arm_task1_top
arm_task1_top:
    .space  0x10000
boot_stack_top:
