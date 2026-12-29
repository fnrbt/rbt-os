module UiTextAsset

// Only the native host can resolve the image asset. Pass a byte reader and
// its extent to the portable decoder once per paint, not once per glyph.
let reader () =
    let address = rtBootRd 0xA8L
    let length = rtBootRd 0xB0L
    let image = rtBootRd 0x80L
    let size = rtBootRd 0x88L
    let valid =
        image > 0L && address >= image && length > 0L && length <= 0x7fffffffL &&
        size >= length && address - image <= size - length
    let read (offset: int) = Raw.rd8 (address + int64 offset)
    struct (read, (if valid then int length else 0))
