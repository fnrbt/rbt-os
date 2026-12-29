module UsbHidWire

// Keyboard: replace the reserved second byte with the operation. A valid
// reply carries the changed modifier mask there, and up to six released
// usages above it. Fetch newly pressed usages only when flagged.
let keyboard report = (report &&& ~~~0xFF00L) ||| 0x100L
let mouse report = (report &&& 0xFFFFFFFFL) <<< 16 ||| 0x200L
let presses = 0x300L
let ignored = 0L
let accepted = 1L
let more = 2L
let usage report index = int ((report >>> (8 * index)) &&& 255L)
let motion buttons x y wheel =
    int64 buttons ||| ((int64 x &&& 65535L) <<< 8) ||| ((int64 y &&& 65535L) <<< 24) ||| ((int64 wheel &&& 65535L) <<< 40)
let delta reply shift = (int ((reply >>> shift) &&& 65535L) ^^^ 32768) - 32768
