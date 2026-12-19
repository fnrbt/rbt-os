/* RBX1 offsets are relative to the beginning of the grant. */
OUTPUT_FORMAT(binary)
SECTIONS {
    .header 0 : {
        LONG(0x31584252)
        LONG(image_end)
        LONG(rbx_entry)
        LONG(text_end)
    }
    .text : { *(.text .text.*) text_end = .; }
    .rodata : { *(.rodata .rodata.*) }
    image_end = .;
    /DISCARD/ : { *(.comment .note.GNU-stack .note.gnu.property) }
    .unexpected : { *(*) }
    ASSERT(SIZEOF(.unexpected) == 0, "scalar module requires state or unsupported sections")
    ASSERT(image_end <= 2097152, "box exceeds contiguous storage limit")
}
