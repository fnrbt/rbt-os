ENTRY(run)
PHDRS {
    text PT_LOAD FLAGS(5);
    constant PT_LOAD FLAGS(4);
    data PT_LOAD FLAGS(6);
}
SECTIONS {
    . = 0x8000001000;
    .text : { *(.text* INIT) } :text
    . = ALIGN(4096);
    .rodata : { *(.rodata* .rdata* .data.rel.ro*) } :constant
    . = ALIGN(4096);
    .data : { *(.data* .bss* COMMON) } :data
    ASSERT(. <= 0x8000020000, "component overlaps entry bridge")
    /DISCARD/ : { *(.comment .note* .eh_frame*) }
}
