/* Freestanding x86-64 linker script for rbt-os ring-3 PAL guests (UserProcess).
 *
 * Layout:
 *   0x8000010000  PT_LOAD RX (PF_R | PF_X): .text, .text.*, .rodata, .rodata.*
 *   next 4 KiB    PT_LOAD RW (PF_R | PF_W): .data, .data.*, .bss, .bss.*, COMMON
 */
ENTRY(_start)

PHDRS
{
    text PT_LOAD FLAGS(5); /* PF_R | PF_X */
    data PT_LOAD FLAGS(6); /* PF_R | PF_W */
}

SECTIONS
{
    . = 0x8000010000;

    .text ALIGN(0x1000) : {
        *(.text.startup*)
        *(.text._start)
        *(.text*)
    } :text

    .rodata ALIGN(0x1000) : {
        *(.rodata*)
    } :text

    . = ALIGN(0x1000);

    .data ALIGN(0x1000) : {
        *(.data*)
    } :data

    .bss ALIGN(0x1000) : {
        *(.bss*)
        *(COMMON)
    } :data

    /DISCARD/ : {
        *(.eh_frame*)
        *(.note*)
        *(.comment*)
        *(.gnu.hash*)
        *(.dynsym*)
        *(.dynstr*)
    }
}
