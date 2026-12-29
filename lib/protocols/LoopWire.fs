/// One display, one event loop. The actor never sees events, grants, pointers
/// or callbacks. A source is an index in this binding's wait set only.
module LoopWire

[<Literal>]
let Bind = 87
[<Literal>]
let Wait = 88
[<Literal>]
let Wake = 89
[<Literal>]
let Work = 90
[<Literal>]
let Finish = 91

// Bind: client count, input count. The fixed tail of the set is capture,
// display, parent replies and audio, followed by the supplied callbacks.
[<Literal>]
let Hosted = 0x100000
[<Literal>]
let Clock = 0x200000
[<Literal>]
let Failed = 0x400000
[<Literal>]
let SourceMask = 0xFFFFF

// Wait and Work: microseconds modulo 2^32 and observations.
[<Literal>]
let Dirty = 1
[<Literal>]
let Closing = 2
[<Literal>]
let Blocked = 4
[<Literal>]
let Console = 8
[<Literal>]
let InputEnded = 16
[<Literal>]
let Lifecycle = 32

// Wait reply: delay in microseconds (-1 for indefinite), writable surface
// mask, then additional wait interests. Hardware deadlines stay local.
[<Literal>]
let DisplayWait = 256
[<Literal>]
let ParentWait = 512
[<Literal>]
let ConsoleWait = 1024

// Extra sources cannot alias any fixed source or each other.
[<Literal>]
let ConsoleSource = -1
[<Literal>]
let ControlBase = -2
[<Literal>]
let ParentSource = -10
[<Literal>]
let FenceSource = -11
[<Literal>]
let Timer = -12
[<Literal>]
let Closed = 0x100000
[<Literal>]
let FenceDue = 0x200000

let wake source msg closed due =
    let flags = (if closed then Closed else 0) ||| (if due then FenceDue else 0)
    CompositWire.request Wake msg ((source - Timer) ||| flags)

// Finish: vacant dynamic client slots and lifecycle observations.
[<Literal>]
let Detached = 1
[<Literal>]
let LaunchPending = 2
[<Literal>]
let AttachPending = 4
[<Literal>]
let Capturing = 8

// Ordered bytecode, low byte first. Plan* is a tail call after observing
// effects of preceding actions. Drain has one operand (extra record bound).
[<Literal>]
let PlanWait = 1
[<Literal>]
let PlanWork = 2
[<Literal>]
let PlanFinish = 3
[<Literal>]
let ServiceDisplay = 4
[<Literal>]
let Hotplug = 5
[<Literal>]
let Promote = 6
[<Literal>]
let ParentWritable = 7
[<Literal>]
let RetryControl = 8
[<Literal>]
let ResetControl = 9
[<Literal>]
let Serve = 10
[<Literal>]
let Reap = 11
[<Literal>]
let Drain = 12
[<Literal>]
let Callback = 13
[<Literal>]
let Audio = 14
[<Literal>]
let ReplaceDisplay = 15
[<Literal>]
let ParentReply = 16
[<Literal>]
let CaptureRequest = 17
[<Literal>]
let Retire = 18
[<Literal>]
let Tick = 19
[<Literal>]
let DrainConsole = 20
[<Literal>]
let Flush = 21
[<Literal>]
let Capture = 22
[<Literal>]
let RetireCapture = 23
[<Literal>]
let SkipLaunch = 24
[<Literal>]
let RejectAttach = 25
[<Literal>]
let Refresh = 26
[<Literal>]
let Checkpoint = 27
[<Literal>]
let Timeout = 28
[<Literal>]
let Stop = 29
[<Literal>]
let LaunchBase = 32
[<Literal>]
let AttachBase = 40
