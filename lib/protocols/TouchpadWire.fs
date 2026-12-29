module TouchpadWire

// One device per actor. Configure geometry, then (for HID) install bit
// fields relative to the payload following the report ID. A report is a
// sequence of seven-byte little-endian chunks, a short tail, then a clock.
let geometry fingers maxX maxY =
    1L ||| (int64 fingers <<< 8) ||| (int64 maxX <<< 16) ||| (int64 maxY <<< 32)
let resolution x y = 2L ||| (int64 x <<< 8) ||| (int64 y <<< 32)
let field index offset size = 3L ||| (int64 index <<< 8) ||| (int64 offset <<< 16) ||| (int64 size <<< 32)
let fingerBase i = 3 + i * 5   // count, scan, button; then tip, confidence, id, x, y
let lost = 4L
let chunk bytes data = int64 (8 + bytes) ||| (data <<< 8)
let hid now = 16L ||| (now <<< 8)
let elan now = 17L ||| (now <<< 8)
let stick data = 18L ||| (data <<< 8)
let contact index = 19L ||| (int64 index <<< 8)
let bits word shift mask = int ((word >>> shift) &&& mask)
let signed word shift sign = (bits word shift (int64 (sign * 2 - 1)) ^^^ sign) - sign

let ack = 1L
let partial = 2L
let badReport = 3L
let padFrame = 4L
let stickFrame = 5L
let droppedScan = 8L

// Monitor-only contacts. An Elan slot is its own tracking ID.
let rawContact id tip confidence x y =
    int64 id ||| (int64 tip <<< 29) ||| (int64 confidence <<< 30) ||| (int64 x <<< 31) ||| (int64 y <<< 47)
let tracking c = bits c 0 0x1FFFFFFFL
let tip c = bits c 29 1L
let confidence c = bits c 30 1L
let posX c = bits c 31 65535L
let posY c = bits c 47 65535L

// At most one motion vector per scan: signed 21-bit pointer or wheel
// deltas. Edge and tap encode -1 (absent), 0, 1 by adding one.
let vector x y scroll =
    ((int64 x &&& 0x1FFFFFL) <<< 16) ||| ((int64 y &&& 0x1FFFFFL) <<< 37) |||
    (if scroll then 1L <<< 58 else 0L)
let pad count active button edge tap motion =
    padFrame ||| (int64 count <<< 4) ||| (int64 active <<< 8) ||| (int64 button <<< 12) |||
    (int64 (edge + 1) <<< 13) ||| (int64 (tap + 1) <<< 59) ||| motion
let motionX w = signed w 16 0x100000
let motionY w = signed w 37 0x100000
let scrolling w = w &&& (1L <<< 58) <> 0L
let edge w = bits w 13 3L - 1
let tap w = bits w 59 3L - 1

// Stick motion is bounded by the six input bytes. With middle down the
// desktop receives wheel detents instead; the monitor always gets raw dx/dy.
let stickResult buttons changed edges click dx dy x y =
    stickFrame ||| (int64 buttons <<< 4) ||| (int64 changed <<< 7) ||| (int64 edges <<< 10) |||
    (if click then 4096L else 0L) ||| ((int64 dx &&& 2047L) <<< 13) ||| ((int64 dy &&& 2047L) <<< 24) |||
    ((int64 x &&& 2047L) <<< 35) ||| ((int64 y &&& 2047L) <<< 46)
