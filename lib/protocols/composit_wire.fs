/// Managed compositor v1. The native closure entry takes one word and returns
/// one word. IDs are local to this display, never references to host windows.
module CompositWire

let capacity = 8

[<Literal>]
let Map = 1
[<Literal>]
let Remove = 2
[<Literal>]
let Raise = 3
[<Literal>]
let Focus = 4
[<Literal>]
let Focused = 5
[<Literal>]
let SelectWorkspace = 6
[<Literal>]
let MoveToWorkspace = 7
[<Literal>]
let Workspace = 8
[<Literal>]
let IsVisible = 9
[<Literal>]
let Count = 10
[<Literal>]
let Item = 11
[<Literal>]
let Replacement = 12
[<Literal>]
let Collect = 13
[<Literal>]
let Place = 14
[<Literal>]
let WorkspaceOf = 15

// Check before publishing an instance. Older RMC1 closures return -1 for
// unknown ops, which is not a safe default for packed scene replies.
[<Literal>]
let SceneVersion = 16
[<Literal>]
let sceneAbi = 0x53434E36L
[<Literal>]
let RequestFrame = 17
[<Literal>]
let BeginFrame = 18
[<Literal>]
let FinishFrame = 19
[<Literal>]
let Pending = 20
[<Literal>]
let ShortcutKey = 21

// Single-writer transaction: set the work area and request fields, plan
// against the committed projection, then read the proposed origin and size.
// Only the host can commit geometry (via project) or allocate a new slot.
[<Literal>]
let WindowField = 22
[<Literal>]
let WindowPlan = 23

// The high byte identifies operations on one desktop instance. 1..31 are
// scene, frame and lease operations. 32..63 are reserved for packaged shell
// messages. Seat, delivery and drawing extend this same host boundary.
[<Literal>]
let SeatBase = 64
[<Literal>]
let DeliveryOp = 80
// Drag geometry is sampled from the current projection and seat at grab
// time. Each axis query supplies a work area (origin, extent).
[<Literal>]
let BeginDrag = 81
[<Literal>]
let DragX = 82
[<Literal>]
let DragY = 83
[<Literal>]
let WorkX = 84
[<Literal>]
let WorkY = 85
[<Literal>]
let WindowOpened = 86
// 87..91 are the event-loop continuations (LoopWire).
[<Literal>]
let MinContent = 24
[<Literal>]
let MaxContentWidth = 3840
[<Literal>]
let MaxContentHeight = 2160
[<Literal>]
let DrawBase = 96
[<Literal>]
let ScreenBase = 240
// Order and Paint: hidden mask in arg. Low nibble is the frontmost
// sid + 1; zero ends the list. Paint includes the first opaque cover
// or sets bit 32 if the background must also be painted.
// Pick: arg is the mask of eligible intersections, result is sid or -1.
[<Literal>]
let Order = 24
[<Literal>]
let Pick = 25
[<Literal>]
let Paint = 26
[<Literal>]
let background = 0x100000000L

// Shortcut replies. Snap replies double as tile codes.
[<Literal>]
let SnapLeft = 1
[<Literal>]
let SnapRight = 2
[<Literal>]
let SnapTop = 3
[<Literal>]
let SnapBottom = 4
[<Literal>]
let SnapMaximize = 5
[<Literal>]
let SnapRestore = 6

// WindowPlan: arg = local slot (resolved parent or -1 for open).
// extra: action (including Snap codes), current mode << 4, then facts.
[<Literal>]
let Open = 7
[<Literal>]
let Move = 8
[<Literal>]
let Resize = 9
[<Literal>]
let Toggle = 10
[<Literal>]
let Reflow = 11
[<Literal>]
let Sibling = 12
[<Literal>]
let Framed = 64
[<Literal>]
let Negotiated = 128
[<Literal>]
let Desktop = 256
[<Literal>]
let Marked = 512
[<Literal>]
let ShellPlacement = 1024
[<Literal>]
let Absolute = 2048

// Plan result: -1 rejects; low two bits are windowed, fullscreen or
// maximized. Moving alone preserves the backing and configure serial.
[<Literal>]
let MoveOnly = 4
[<Literal>]
let EndDrag = 8

// WindowField indices. Inputs retain all 32 bits (including negative hints).
[<Literal>]
let ScreenWidth = 0
[<Literal>]
let ScreenHeight = 1
[<Literal>]
let HintX = 2
[<Literal>]
let HintY = 3
[<Literal>]
let HintWidth = 4
[<Literal>]
let HintHeight = 5
[<Literal>]
let LaneX = 6
[<Literal>]
let LaneY = 7
[<Literal>]
let PlanOrigin = 8
[<Literal>]
let PlanSize = 9

[<Literal>]
let KeyClose = 7
[<Literal>]
let KeyLauncher = 8
[<Literal>]
let KeyHelp = 9
[<Literal>]
let KeyLock = 10
[<Literal>]
let KeyWorkspace = 16
[<Literal>]
let KeyMove = 32

// The first argument can be -1 (background focus). The second is unsigned.
let request (op: int) (arg: int) (extra: int) =
    (int64 op <<< 56) ||| ((int64 extra &&& 0xFFFFFFL) <<< 32) ||| (int64 arg &&& 0xFFFFFFFFL)
