/// Orbit as a dynamically loaded RBP1 package: one closure, called with the operation in
/// the high byte and a borrowed page address, valid only during the call, in the rest.
/// Built by build.sh; not part of BOOTX64.EFI.
///
/// The guest has no window and paints no pixels. Paint encodes a Render/1 envelope into a
/// buffer lent by the host, which submits it through its own endpoint.
///
///   Init  (1)  +0 width, +4 height: 240 .. 960 x 180 .. 620, as fitted to the desktop at
///              launch. Resets the scene. If refused, nothing changes.
///   Paint (2)  +12 width, +16 height, +24 buffer address (i64), +32 its capacity, +40 serial.
///              The size must be that of the last successful Init: there is no live resize.
///              The guest writes the envelope's length to +36, or 0 if it replies 0.
///   Input (6)  +0 RawSurface scalar, +4 x, +8 y, +12 modifiers, +16 printable character.
///   Tick  (7)  +0 milliseconds since Init. Keep sending it while paused or unfocused.
///
/// Fields are i32 unless marked. Input and Tick reply 1 if the picture changed, else 0.
/// Other operations reply 0, among them the optional typefaces (5): there is no text here.
module PkgOrbitApp

open Managed.Api
open ShellWire

[<Literal>]
let private opInit = 1
[<Literal>]
let private opPaint = 2
[<Literal>]
let private opInput = 6
[<Literal>]
let private opTick = 7

/// Least size, as PkgAppHost's.
[<Literal>]
let private MinWidth = 240
[<Literal>]
let private MinHeight = 180
/// Preferred size, which a launch may only reduce.
[<Literal>]
let private MaxWidth = 960
[<Literal>]
let private MaxHeight = 620
/// Least capacity of the command buffer. The largest envelope, the first, is below 64 KiB.
[<Literal>]
let private MinCapacity = 262144

[<Literal>]
let private SpaceDown = 0x01010039 // Repeats are 0x01020039.
[<Literal>]
let private LeftDown = 0x03010110
[<Literal>]
let private LeftUp = 0x03000110
[<Literal>]
let private FocusOut = 0x05000000
[<Literal>]
let private PointerKind = 2

/// Milliseconds per turn, at 45 degrees per second.
[<Literal>]
let private TurnMs = 8000
[<Literal>]
let private MaxPitch = 35

type private State =
    { mutable Ready: bool
      /// Size at the last successful Init.
      mutable Width: int
      mutable Height: int
      mutable Paused: bool
      /// Clock at the last tick, whether or not paused.
      mutable Clock: int
      /// Position in the current turn. Milliseconds, so that no fraction of a degree is lost.
      mutable Turn: int
      mutable Yaw: int
      mutable Pitch: int
      mutable Dragging: bool
      mutable X: int
      mutable Y: int }

let private rotation (st: State) : int = st.Turn * 45 / 1000

let private handleInit (st: State) (page: KPtr) : int64 =
    let width = kRd32 page 0<bytes>
    let height = kRd32 page 4<bytes>
    if width < MinWidth || width > MaxWidth || height < MinHeight || height > MaxHeight then 0L
    else
        st.Ready <- true
        st.Width <- width
        st.Height <- height
        st.Paused <- false
        st.Clock <- 0
        st.Turn <- 0
        st.Yaw <- 0
        st.Pitch <- 0
        st.Dragging <- false
        1L

let private handlePaint (st: State) (page: KPtr) : int64 =
    let width = kRd32 page 12<bytes>
    let height = kRd32 page 16<bytes>
    let target = kRdPtr page 24<bytes>
    let capacity = kRd32 page 32<bytes>
    let serial = kRd32 page 40<bytes>
    kWr32 page 36<bytes> 0
    if not st.Ready || width <> st.Width || height <> st.Height || kIsNull target || capacity < MinCapacity || serial < 1 then 0L
    else
        let envelope = OrbitScene.frame serial width height (rotation st) st.Yaw st.Pitch
        if envelope.Length = 0 || envelope.Length > MinCapacity then 0L
        else
            kCopyArrayBytes target envelope 0 envelope.Length
            kWr32 page 36<bytes> envelope.Length
            1L

let private handleTick (st: State) (page: KPtr) : int64 =
    if not st.Ready then 0L
    else
        let now = kRd32 page 0<bytes>
        // Also right when the 32-bit clock wraps.
        let elapsed = now - st.Clock
        if elapsed <= 0 then 0L
        else
            st.Clock <- now
            if st.Paused then 0L
            else
                let before = rotation st
                st.Turn <- (st.Turn + elapsed % TurnMs) % TurnMs
                // A long delay can be a whole turn, which needs no new frame.
                if rotation st <> before then 1L else 0L

let private drag (st: State) (x: int) (y: int) : int64 =
    let yaw = ((st.Yaw + (x - st.X)) % 360 + 360) % 360
    let moved = st.Pitch + (y - st.Y)
    let pitch = if moved > MaxPitch then MaxPitch elif moved < -MaxPitch then -MaxPitch else moved
    let changed = yaw <> st.Yaw || pitch <> st.Pitch
    st.X <- x
    st.Y <- y
    st.Yaw <- yaw
    st.Pitch <- pitch
    if changed then 1L else 0L

let private handleInput (st: State) (page: KPtr) : int64 =
    let scalar = kRd32 page 0<bytes>
    let x = kRd32 page 4<bytes>
    let y = kRd32 page 8<bytes>
    if not st.Ready then 0L
    elif scalar = SpaceDown then
        st.Paused <- not st.Paused
        0L // The picture is the same until the next tick.
    elif scalar = LeftDown then
        st.Dragging <- true
        st.X <- x
        st.Y <- y
        0L
    elif scalar = LeftUp || scalar = FocusOut then
        st.Dragging <- false
        0L
    elif st.Dragging && (scalar >>> 24) = PointerKind then drag st x y
    else 0L

let main (slot: int64) =
    let st =
        { Ready = false
          Width = 0
          Height = 0
          Paused = false
          Clock = 0
          Turn = 0
          Yaw = 0
          Pitch = 0
          Dragging = false
          X = 0
          Y = 0 }
    let run (word: int64) =
        let op = int (uint64 word >>> 56)
        let page = kptrOf (payload word)
        if word = CompositWire.request CompositWire.Collect 0 0 then collect ()
        elif kIsNull page then 0L
        elif op = opInit then handleInit st page
        elif op = opPaint then handlePaint st page
        elif op = opInput then handleInput st page
        elif op = opTick then handleTick st page
        else 0L
    publish slot run
    collect ()
