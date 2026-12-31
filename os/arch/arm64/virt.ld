/* arm64 Linux boot Image for QEMU `virt`, linked at the address where QEMU loads it: the RAM base
   0x40000000 + 2 MiB, for text_offset 0. ld.lld -T os/arm64/virt.ld --oformat=binary */

ENTRY(_start)

SECTIONS
{
    . = 0x40200000;

    .text : {
        KEEP(*(.head.text))         /* the Image header must come first */
        *(.text .text.*)
    }

    .rodata : { *(.rodata .rodata.*) }

    /* The position-independent user startup and system call shim, in a page of their own. The kernel only
       copies it. The managed user program is in .rodata. */
    .user : ALIGN(4096) {
        arm_user_start = .;
        KEEP(*(.user.entry))        /* arm_user_entry must come first */
        arm_user_code_end = .;
        . = ALIGN(4096);
        arm_user_end = .;
    }

    /* Everything from here on is writable. */
    . = ALIGN(4096);
    data_start = .;
    .data : { *(.data .data.*) }

    /* Not in the file. virt.S zeroes bss_start..image_end, which includes the stacks. */
    . = ALIGN(4096);
    bss_start = .;
    .bss (NOLOAD) : { *(.bss .bss.* COMMON) }

    . = ALIGN(4096);
    image_end = .;
    image_size = image_end - _start;
}

ASSERT(_start == 0x40200000, "the Image header is not first")
ASSERT((arm_vectors & 0x7ff) == 0, "arm_vectors is not 2 KiB aligned")
ASSERT((el2_vectors & 0x7ff) == 0, "el2_vectors is not 2 KiB aligned")
ASSERT(arm_user_code_end > arm_user_start, "the user page is empty")
ASSERT(arm_user_entry == arm_user_start, "arm_user_entry is not first in the user page")
ASSERT(arm_user_end - arm_user_start == 0x1000, "the user startup and shim are not exactly one page")
ASSERT(arm_user_syscall >= arm_user_start && arm_user_syscall < arm_user_syscall_end && arm_user_syscall_end <= arm_user_code_end, "arm_user_syscall is not inside the user code")
ASSERT(arm_user_ipc >= arm_user_syscall && arm_user_ipc + 4 < arm_user_syscall_end, "arm_user_ipc is not inside arm_user_syscall")
