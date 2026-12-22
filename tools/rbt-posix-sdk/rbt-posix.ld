/* Freestanding x86-64 ET_EXEC linker script for rbt-os ring-3 POSIX guests.
 *
 * Strict W^X layout (zero RWE PT_LOAD segments):
 *   0x8000010000  PT_LOAD RX (PF_R | PF_X): ELF headers, .text, __managedcode,
 *                 __unbox, .rodata, .dotnet_eh_table, .eh_frame, .gcc_except_table
 *   page-aligned  PT_LOAD RW (PF_R | PF_W): .data.rel.ro, .init_array, .fini_array,
 *                 .got, .tdata, .tbss, .data, __modules, .hydrated, .bss, COMMON
 *                 (starts at 0x8000020000 for small guests, matching pal.ld,
 *                 or the next 4 KiB page boundary when RX exceeds 64 KiB)
 */
ENTRY(_start)

PHDRS
{
    text PT_LOAD FILEHDR PHDRS FLAGS(5); /* PF_R | PF_X */
    data PT_LOAD FLAGS(6);               /* PF_R | PF_W */
    tls  PT_TLS  FLAGS(4);               /* PF_R */
}

SECTIONS
{
    . = 0x8000010000 + SIZEOF_HEADERS;

    .text ALIGN(0x100) : {
        *(.text.startup*)
        *(.text._start)
        *(.text*)
        . = ALIGN(16);
        PROVIDE_HIDDEN(__start___managedcode = .);
        *(__managedcode)
        PROVIDE_HIDDEN(__stop___managedcode = .);
        . = ALIGN(16);
        PROVIDE_HIDDEN(__start___unbox = .);
        *(__unbox)
        PROVIDE_HIDDEN(__stop___unbox = .);
    } :text

    .rodata ALIGN(0x1000) : {
        *(.rodata*)
        *(.lrodata*)
        *(.dotnet_eh_table*)
    } :text

    .eh_frame_hdr ALIGN(8) : {
        *(.eh_frame_hdr)
    } :text

    .eh_frame ALIGN(8) : {
        PROVIDE_HIDDEN(__eh_frame_start = .);
        KEEP(*(.eh_frame*))
        PROVIDE_HIDDEN(__eh_frame_end = .);
    } :text

    .gcc_except_table ALIGN(8) : {
        *(.gcc_except_table*)
    } :text

    . = MAX(ALIGN(0x1000), 0x8000020000);

    .data.rel.ro ALIGN(0x1000) : {
        *(.data.rel.ro*)
    } :data

    .init_array ALIGN(8) : {
        PROVIDE_HIDDEN(__init_array_start = .);
        KEEP(*(SORT_BY_INIT_PRIORITY(.init_array.*) SORT_BY_INIT_PRIORITY(.ctors.*)))
        KEEP(*(.init_array .ctors))
        PROVIDE_HIDDEN(__init_array_end = .);
    } :data

    .fini_array ALIGN(8) : {
        PROVIDE_HIDDEN(__fini_array_start = .);
        KEEP(*(SORT_BY_INIT_PRIORITY(.fini_array.*) SORT_BY_INIT_PRIORITY(.dtors.*)))
        KEEP(*(.fini_array .dtors))
        PROVIDE_HIDDEN(__fini_array_end = .);
    } :data

    .got ALIGN(8) : {
        *(.got .got.plt)
    } :data

    .tdata ALIGN(8) : {
        *(.tdata*)
    } :data :tls

    .tbss ALIGN(8) : {
        *(.tbss*)
    } :data :tls

    .data ALIGN(0x1000) : {
        *(.data*)
        *(.ldata*)
        . = ALIGN(8);
        PROVIDE_HIDDEN(__start___modules = .);
        *(__modules)
        PROVIDE_HIDDEN(__stop___modules = .);
    } :data

    .bss ALIGN(0x1000) : {
        *(.hydrated*)
        *(.bss*)
        *(.lbss*)
        *(COMMON)
    } :data

    /DISCARD/ : {
        *(.note*)
        *(.comment*)
        *(.gnu.hash*)
        *(.dynsym*)
        *(.dynstr*)
    }
}
