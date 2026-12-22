/* Freestanding x86-64 linker script for rbt-os ring-3 JVM guest (UmSandbox).
 *
 * Layout (strict W^X — zero RWX segments):
 *   0x8000010000  PT_LOAD RX (PF_R | PF_X): .text, .rodata, .lrodata  (192 KiB window)
 *   0x8000040000  PT_LOAD RW (PF_R | PF_W): .data, .ldata, .bss, .lbss, COMMON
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

    ASSERT(. <= 0x8000040000, "jvm.ld: RX segment exceeds 192 KiB window (0x8000040000)")

    . = 0x8000040000;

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
