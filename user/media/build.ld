/* User window, non-overlapping page permissions. Only PT_LOAD records are
   understood by the native worker loader. */
ENTRY(_start)
PHDRS {
    code PT_LOAD FLAGS(5);
    ro   PT_LOAD FLAGS(4);
    data PT_LOAD FLAGS(6);
}
SECTIONS {
    . = 0x8000000000;
    .text : { *(.text._start) *(.text .text.*) } :code
    .rodata ALIGN(4096) : { *(.rodata .rodata.*) *(.data.rel.ro .data.rel.ro.*) } :ro
    .data ALIGN(4096) : { *(.data .data.*) *(.got .got.*) } :data
    .bss (NOLOAD) : { *(.bss .bss.* COMMON) } :data
    .unsupported : { *(.tdata .tdata.* .tbss .tbss.* .init_array* .fini_array*) }
    ASSERT(SIZEOF(.unsupported) == 0, "worker cannot require TLS or constructors")
    ASSERT(. < 0x8020000000, "worker exceeds user image window")
    /DISCARD/ : { *(.eh_frame* .comment .note.*) }
}
