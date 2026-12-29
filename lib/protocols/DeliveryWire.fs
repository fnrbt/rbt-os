/// One display, eight provider-assigned surface slots. Neither surface
/// tokens nor endpoint grants cross this boundary.
module DeliveryWire


// Control commands. The four event codes also form the acknowledgement
// mask; ack only records copied by the transport, never attempted sends.
[<Literal>]
let FocusOut = 1
[<Literal>]
let FocusIn = 2
[<Literal>]
let Configure = 4
[<Literal>]
let Close = 8
[<Literal>]
let Retry = 9
[<Literal>]
let Ack = 10
[<Literal>]
let Reset = 11

// Ephemeral input. Argument is the current number of free SPSC words.
[<Literal>]
let Key = 12
[<Literal>]
let Motion = 13
[<Literal>]
let GrabMotion = 14
[<Literal>]
let Button = 15
[<Literal>]
let Axis = 16

let control op sid resizing =
    op ||| (sid <<< 8) ||| (if resizing then 0x10000 else 0)

let request op sid resizing arg =
    CompositWire.request CompositWire.DeliveryOp arg (control op sid resizing)

// A control reply carries a readiness snapshot, up to four ordered event
// codes (least significant nibble first), and the latest configure serial.
// Cache both wake thresholds: a drag can end without another enqueue.
let status (reply: int64) = int reply &&& 0xfff
let focusReady snapshot = snapshot &&& (FocusOut ||| FocusIn) = 0
let configuring snapshot = snapshot &&& Configure <> 0
let waitWords snapshot resizing = (snapshot >>> (if resizing then 8 else 4)) &&& 15
let plan (reply: int64) = (int reply >>> 12) &&& 0xffff
let serial (reply: int64) = int (reply >>> 32)
