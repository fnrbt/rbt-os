/* Managed EL0 image, linked at its fixed user address. The kernel copies and maps its pages:
     0x4000020000  header and text, 8 pages   read-only, executable
     0x4000028000  .rodata, 1 page            read-only
     0x4000029000  .data and .bss, 1 page     read-write
   The word after the last page is for the kernel and is not mapped.
   ld.lld -T os/arm64/user_managed.ld --oformat=binary */

ENTRY(rt_kernel_start)

SECTIONS
{
    /* os/arm64/user_task.S calls the first word with the second in x1. */
    .header 0x4000020000 : {
        user_managed_base = .;
        QUAD(rt_kernel_start)
        QUAD(arm_runtime_main)
    }

    /* The program comes first, then the runtime. No address here, so excess alignment is caught below. */
    .text : {
        *(.text .text.*)
        user_managed_text_end = .;
    }

    .rodata 0x4000028000 : { *(.rodata .rodata.*) }

    /* .bss is part of the file: the kernel copies whole pages and zeroes nothing. */
    .data 0x4000029000 : { *(.data .data.*) *(.bss .bss.* COMMON) }

    .metadata 0x400002a000 : { QUAD(user_managed_text_end - user_managed_base) }
}

ASSERT(user_managed_base == 0x4000020000, "the header is not at the image base")
ASSERT(ADDR(.text) == 0x4000020010, "the text does not directly follow the header")
ASSERT(user_managed_text_end > 0x4000020010, "the text is empty")
ASSERT(user_managed_text_end <= 0x4000028000, "the header and text are larger than 32 KiB")
ASSERT(SIZEOF(.rodata) <= 0x1000, ".rodata is larger than one page")
ASSERT(SIZEOF(.data) <= 0x1000, ".data and .bss are larger than one page")
ASSERT(rt_kernel_start >= 0x4000020010 && rt_kernel_start < user_managed_text_end, "rt_kernel_start is not in the text")
ASSERT((rt_kernel_start & 3) == 0, "rt_kernel_start is misaligned")
ASSERT(arm_runtime_main >= 0x4000020010 && arm_runtime_main < user_managed_text_end, "arm_runtime_main is not in the text")
ASSERT((arm_runtime_main & 3) == 0, "arm_runtime_main is misaligned")
