// arm64 Linux boot Image for QEMU `virt`: header, CPU setup and the boot phases in order.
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

// Across the phases: x19 = device tree, x20 = arm_boot_info, x21 = 16 MiB scratch.
boot:
    msr     daifset, #0xf
    mrs     x9, CurrentEL
    cmp     x9, #(1 << 2)
    b.ne    park
    adr     x9, _start              // absolute addresses are only right at the linked base
    ldr     x10, link_base
    cmp     x9, x10
    b.ne    park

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
    lea     x9, boot_stack_top
    mov     sp, x9
    mov     x29, xzr
    mov     x30, xzr
    mov     x19, x0
    lea     x20, arm_boot_info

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

    mov     x0, x20                 // 4: managed runtime; collections << 32 | checksum
    lea     x1, arm_runtime_main
    bl      rt_kernel_start
    check   4, le

    mov     x0, x19                 // Check if Apple Silicon M1-M3 SoC (AIC + ANS2 NVMe)
    bl      arm_is_apple_soc
    cbnz    x0, apple_soc_boot

    mov     x0, x19                 // Check if interactive desktop mode (rbt.desktop=1|2)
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
    mov     x0, x19                 // Optional BLK/NET when fixture token is present
    bl      arm_has_blk_fixture
    cbz     x0, desktop_devices

    mov     x0, x19
    add     x1, x21, #0x800, lsl #12
    bl      arm_block
    check   5

    mov     x0, x19
    add     x1, x21, #0x900, lsl #12
    bl      arm_network
    check   6

desktop_devices:
    mov     x0, x19                 // 10: PCIe ECAM + VirtIO-input discovery, scratch + 15 MiB
    mov     x1, x20
    add     x2, x21, #0xf00, lsl #12
    bl      arm_pcie_input
    check   10

    // Publish monotonic ARM64 Generic Timer frequency & boot counter for RO Clock Page
    mrs     x9, cntfrq_el0
    str     x9, [x20, #0xe10]
    isb
    mrs     x9, cntvct_el0
    str     x9, [x20, #0xe18]
    str     x9, [x20, #0xe20]

    mov     x0, x19                 // 11: Interactive ARM64 Desktop Init (GPU at +10 MiB, IO/State at +15 MiB)
    mov     x1, x20
    add     x2, x21, #0xa00, lsl #12
    add     x3, x21, #0xf00, lsl #12
    bl      arm_desktop_init
    mov     x1, #11
    cbz     x0, failed

desktop_loop:
    isb
    mrs     x9, cntvct_el0          // Refresh live monotonic counter for RO Clock Page
    str     x9, [x20, #0xe20]

    mov     x0, x19
    mov     x1, x20
    add     x2, x21, #0xa00, lsl #12
    add     x3, x21, #0xf00, lsl #12
    bl      arm_desktop_step        // 0 = exit, 1 = continue, 2 = spawn live Ring-3 EL0 session
    cbz     x0, power_off
    cmp     x0, #2
    b.ne    desktop_loop

    // Live interactive Ring-3 EL0 user process spawn (Client + Service, moving GC, zero-copy IPC & Grant, full reap!)
    user_session
    b       desktop_loop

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

    .bss
    .balign 4096
    .global arm_boot_info
arm_boot_info:                      // +0 dtb, +8 uart, +16 ram, +24 size, +32 cpus,
    .space  4096                    // +0x90 runtime window base, +0x98 its size,
                                    // +0x900 managed user image, +0x938 its text end offset,
                                    // +0x940 its program text length
endpoint_state:                     // supervisor only; arm_ipc_launch gets its address
    .space  4096
memory_state:
    .space  4096
    .space  0x4000
    .global arm_task0_top
arm_task0_top:
    .space  0x4000
    .global arm_task1_top
arm_task1_top:
    .space  0x10000
boot_stack_top:
