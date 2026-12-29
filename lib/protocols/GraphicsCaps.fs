module GraphicsCaps

// Local views of live grants, never serialized function pointers. A display
// driver owns modes and backlight. Hosted desktops only have a window.
type IDisplay =
    abstract member ResizeHint: unit -> struct (int * int)
    abstract member SetMode: width:int * height:int -> bool
    abstract member Brightness: percent:int -> int

// Reader for the body of a physical input packet after the leading event
// was consumed by the scheduler. A parent frame carries no physical seat.
type ISeat =
    abstract member Read: unit -> struct (int * int * int64)

// App-local objects bound once by the SDK. Handles, surfaces and GPU context
// identifiers stay in the adapter. A GPU submission replaces the whole frame.
type IWindow =
    abstract member Invalidate: unit -> unit
    abstract member Close: unit -> unit

type Solid =
    | Fill of left:int * top:int * right:int * bottom:int * rgb:int
    | Triangle of x0:int * y0:int * x1:int * y1:int * x2:int * y2:int * rgb:int

[<Literal>]
let gpuWidth = 1024
[<Literal>]
let gpuHeight = 1024

type IGpu =
    abstract member Present: clear:int * solids:Solid[] -> bool

// Claim the window's text-only input path by calling either method. There
// is no target id: the caret belongs to this window's focused control only.
type ITextInput =
    abstract member SetCaret: x:int * y:int * width:int * height:int -> unit
    abstract member Disable: unit -> unit

type Startup = { Window: IWindow; Gpu: IGpu option; TextInput: ITextInput option }

type IWindowFactory =
    abstract member Create: width:int * height:int * flags:int * x:int * y:int -> int
    abstract member Popup: owner:int * width:int * height:int * flags:int * x:int * y:int -> int
