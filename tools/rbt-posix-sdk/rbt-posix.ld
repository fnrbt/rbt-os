/* Freestanding x86-64 ET_EXEC linker script for rbt-os ring-3 POSIX guests.
 *
 * Strict W^X layout (zero RWE PT_LOAD segments):
 *   0x8000010000  PT_LOAD RX (PF_R | PF_X): .text, .text.*, .rodata, .rodata.*
 *   page-aligned  PT_LOAD RW (PF_R | PF_W): .data, .data.*, .bss, .bss.*, COMMON
 *                 (starts at 0x8000020000 for small guests, matching pal.ld,
 *                 or the next 4 KiB page boundary when RX exceeds 64 KiB)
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
        *(.lrodata*)
    } :text

    . = MAX(ALIGN(0x1000), 0x8000020000);

    .data ALIGN(0x1000) : {
        *(.data*)
        *(.ldata*)
    } :data

    .bss ALIGN(0x1000) : {
        *(.bss*)
        *(.lbss*)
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
