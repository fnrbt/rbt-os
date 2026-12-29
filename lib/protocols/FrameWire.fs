/// Hosted output. Both requests take monotonic microseconds modulo 2^32
/// in arg. Poll takes the presence of damage in extra, Notify an event.
module FrameWire

[<Literal>]
let Poll = 30
[<Literal>]
let Notify = 31

// Poll returns a relative delay in us (zero permits submission), or:
[<Literal>]
let Sleep = -2L
[<Literal>]
let TimedOut = -3L

[<Literal>]
let Submitted = 1
[<Literal>]
let Blocked = 2
[<Literal>]
let Writable = 3
[<Literal>]
let Accepted = 4
[<Literal>]
let Rejected = 5
[<Literal>]
let Closed = 6

// Notify returns elapsed presentation us in the high word and one of
// these effects in the low word. Zero means no host action.
[<Literal>]
let Redamage = 1
[<Literal>]
let Retire = 2
[<Literal>]
let Disconnect = 3
