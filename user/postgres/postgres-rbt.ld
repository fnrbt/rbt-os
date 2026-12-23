/* Freestanding x86-64 ET_EXEC linker script for native PostgreSQL 17 on rbt-os.
 *
 * Matches tools/rbt-posix-sdk/rbt-posix.ld strict W^X layout (zero RWE PT_LOAD
 * segments), and brackets pg17_all.o's .data/.bss so pg_rbt_main.c can cleanly
 * reset PG17's global state between --boot and --single invocations without fork().
 */
ENTRY(_start)

PHDRS
{
    text     PT_LOAD FILEHDR PHDRS FLAGS(5); /* PF_R | PF_X */
    rodata   PT_LOAD FLAGS(4);               /* PF_R */
    data     PT_LOAD FLAGS(6);               /* PF_R | PF_W */
    tls      PT_TLS  FLAGS(4);               /* PF_R */
    eh_frame PT_GNU_EH_FRAME FLAGS(4);       /* PF_R */
}

SECTIONS
{
    . = 0x8000010000 + SIZEOF_HEADERS;

    .text ALIGN(0x100) : {
        *(.text.startup*)
        *(.text._start)
        *(.text*)
    } :text

    . = ALIGN(0x1000);

    .rodata ALIGN(0x1000) : {
        *(.rodata*)
        *(.lrodata*)
    } :rodata

    .eh_frame_hdr ALIGN(8) : {
        *(.eh_frame_hdr)
    } :rodata :eh_frame

    .eh_frame ALIGN(8) : {
        PROVIDE_HIDDEN(__eh_frame_start = .);
        KEEP(*(.eh_frame*))
        PROVIDE_HIDDEN(__eh_frame_end = .);
    } :rodata

    .gcc_except_table ALIGN(8) : {
        *(.gcc_except_table*)
    } :rodata

    . = ALIGN(0x1000);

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
        PROVIDE_HIDDEN(__pg_data_start = .);
        *pg17_all.o(.data*)
        *pg17_all.o(.ldata*)
        . = ALIGN(8);
        PROVIDE_HIDDEN(__pg_data_end = .);
        *(.data*)
        *(.ldata*)
    } :data

    .bss ALIGN(0x1000) : {
        PROVIDE_HIDDEN(__pg_bss_start = .);
        *pg17_all.o(.bss*)
        *pg17_all.o(.lbss*)
        *pg17_all.o(COMMON)
        . = ALIGN(8);
        PROVIDE_HIDDEN(__pg_bss_end = .);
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
