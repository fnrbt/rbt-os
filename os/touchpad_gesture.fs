[<AutoOpen>]
module TouchpadGesture

// Both protocols provide a complete set of contacts per scan. Keep the first
// two ordered by tracking ID, not report order or MT slot reuse. A third finger
// inhibits motion; a palm never contributes to motion or completes a tap.
[<Struct>]
type PadFinger = { Id: int; X: int; Y: int }

type PadGesture =
    { mutable UnitsX: int
      mutable UnitsY: int
      mutable Fingers: int
      mutable First: PadFinger
      mutable Second: PadFinger
      mutable Palm: bool
      mutable Previous: int
      mutable A: PadFinger
      mutable B: PadFinger
      mutable Start: int64<ms>
      mutable Tap: int
      mutable Moving: bool
      mutable RestX: int
      mutable RestY: int
      mutable Button: int
      mutable StickButtons: int
      mutable StickScroll: bool
      mutable StickX: int
      mutable StickY: int }

let padGesture () =
    let none = { Id = -1; X = 0; Y = 0 }
    { UnitsX = 0; UnitsY = 0; Fingers = 0; First = none; Second = none; Palm = false
      Previous = 0; A = none; B = none; Start = 0L<ms>; Tap = 0; Moving = false
      RestX = 0; RestY = 0; Button = 0
      StickButtons = 0; StickScroll = false; StickX = 0; StickY = 0 }

// Counts/mm. If firmware omitted physical dimensions, estimate from a
// laptop-sized surface instead of applying one raw-count gain to every pad.
let padConfigure (p: PadGesture) maxX maxY resX resY =
    p.UnitsX <- if resX > 0 then resX else max 1 (maxX / 100)
    p.UnitsY <- if resY > 0 then resY else max 1 (maxY / 60)

let padFinger (p: PadGesture) id x y =
    let finger = { Id = id; X = x; Y = y }
    if p.Fingers = 0 then p.First <- finger
    elif p.Fingers = 1 then
        if id < p.First.Id then
            p.Second <- p.First
            p.First <- finger
        else p.Second <- finger
    p.Fingers <- p.Fingers + 1

// HID can revoke confidence in the liftoff packet itself. Linux
// hid-multitouch (mt_process_slot) reports a palm before that release so it
// cannot complete a tap. An untracked lift is not a new palm.
let padHidContact (p: PadGesture) id x y tip confident =
    if not confident then
        if tip || (p.Previous > 0 && id = p.A.Id) || (p.Previous = 2 && id = p.B.Id) then
            p.Palm <- true
    elif tip then padFinger p id x y

// Never infer a tap or a pointer delta across a discarded scan. Keep the
// physical button down until we actually see its release.
let padDiscontinuity (p: PadGesture) =
    p.Previous <- 0
    p.Tap <- 0
    p.Palm <- true

let private moved (p: PadGesture) (a: PadFinger) (b: PadFinger) =
    abs (a.X - b.X) >= p.UnitsX || abs (a.Y - b.Y) >= p.UnitsY

let private stationary (p: PadGesture) (a: PadFinger) (b: PadFinger) =
    a.Id = b.Id && not (moved p a b)

// Keep fractional motion in numerator units, including its sign. Pointer gain
// is 16 pixels/mm. A wheel detent is 3 mm of centroid motion (the input is
// the sum for both fingers, so the divisor is doubled). Positive evdev wheel
// is up; horizontal is positive to the right.
let private padAxis delta rest units scroll =
    let distance = if scroll then units * 6 else units
    let total = rest + (if scroll then delta else delta * 16)
    let steps = total / distance
    struct (steps, total - steps * distance)

[<Struct>]
type PadMotion =
    { X: int; Y: int; Wheel: int; HWheel: int
      ButtonEdge: int    // -1 unchanged, 0 up, 1 down
      TapButton: int }   // -1 none, otherwise evdev-style input button index

let padFinish (p: PadGesture) (now: int64<ms>) button =
    // A thumb pressing the clickpad must not turn an index-finger drag
    // into a scroll. Start with the upper contact and stick to its tracking
    // ID until the button is released, even if the fingers cross.
    if button = 1 && p.Fingers = 2 then
        let dragging = p.Button = 1 && p.Previous = 1
        if (dragging && p.Second.Id = p.A.Id) || (not dragging && p.Second.Y < p.First.Y) then
            p.First <- p.Second
        p.Fingers <- 1
    let n = p.Fingers
    let edge = if button = p.Button || p.StickButtons &&& 1 <> 0 then -1 else button
    let mutable tap = -1
    let mutable dx = 0
    let mutable dy = 0
    if p.Previous = 0 && n > 0 then
        p.Start <- now
        p.Tap <- n
    if button <> 0 || p.Button <> 0 || p.StickButtons <> 0 || n > 2 || p.Palm || now - p.Start > 180L<ms> then p.Tap <- 0
    let same = n = p.Previous && p.First.Id = p.A.Id && (n = 1 || p.Second.Id = p.B.Id)
    if n = 0 then
        tap <- p.Tap - 1
        p.Tap <- 0
    elif n > 2 || not same then
        // A second finger can join a tap and either one can lift first. A
        // replacement without a lift must never inherit movement or a tap.
        if p.Tap > 0 && p.Previous > 0 then
            if n = 2 && p.Tap = 1 && (stationary p p.A p.First || stationary p p.A p.Second) then p.Tap <- 2
            elif n <> 1 || p.Previous <> 2 || not (stationary p p.First p.A || stationary p p.First p.B) then p.Tap <- 0
        p.Moving <- false
        p.RestX <- 0
        p.RestY <- 0
        p.A <- p.First
        p.B <- p.Second
    elif p.Moving || button = 1 || moved p p.First p.A || (n = 2 && moved p p.Second p.B) then
        // Use the original touchdown positions until the dead zone is crossed,
        // so even a slow slide starts moving. Pinches cancel at the centroid.
        p.Moving <- true
        p.Tap <- 0
        let scroll = n = 2
        let sx = p.First.X - p.A.X + (if scroll then p.Second.X - p.B.X else 0)
        let sy = p.First.Y - p.A.Y + (if scroll then p.Second.Y - p.B.Y else 0)
        let struct (x, rx) = padAxis sx p.RestX p.UnitsX scroll
        let struct (y, ry) = padAxis sy p.RestY p.UnitsY scroll
        // Like libinput's two-finger scroll direction lock, suppress drift
        // along the minor axis. Decide in physical units over a detent, not
        // from individual noisy samples. Discard that drift so turning the
        // corner doesn't replay it; a diagonal still drives both axes.
        let mutable lockX = false
        let mutable lockY = false
        if scroll && (x <> 0 || y <> 0) then
            let ax = int64 (abs (p.RestX + sx)) * int64 p.UnitsY
            let ay = int64 (abs (p.RestY + sy)) * int64 p.UnitsX
            lockX <- ax * 3L < ay
            lockY <- ay * 3L < ax
        dx <- if lockX then 0 else x
        dy <- if lockY then 0 else y
        p.RestX <- if lockX then 0 else rx
        p.RestY <- if lockY then 0 else ry
        p.A <- p.First
        p.B <- p.Second
    p.Previous <- n
    p.Fingers <- 0
    p.Palm <- false
    p.Button <- button
    { X = if n = 1 then dx else 0
      Y = if n = 1 then dy else 0
      Wheel = if n = 2 then -dy else 0
      HWheel = if n = 2 then dx else 0
      ButtonEdge = edge; TapButton = tap }

// ELAN 0x5e/0x5f packets carry three buttons even on non-motion
// reports. As in Linux elan_report_trackpoint, only tag 6 has deltas.
let elanStickPacket flags hiX hiY tag loX loY =
    let buttons = flags &&& 7
    if tag &&& 15 <> 6 then struct (buttons, 0, 0)
    else struct (buttons, loX - ((hiX ^^^ 128) <<< 1), ((hiY ^^^ 128) <<< 1) - loY)

// A pointing stick has no wheel. Reserve middle until release, sending
// a click for a stationary press or scrolling for a drag. Keep sub-detent
// motion on each axis until release. Never advance the touchpad scan.
let stickFrame (p: PadGesture) buttons dx dy =
    let previous = p.StickButtons
    p.StickButtons <- buttons
    if buttons <> 0 || dx <> 0 || dy <> 0 then p.Tap <- 0
    // Both pointing devices feed the same desktop seat. Do not release
    // left while the other physical button still owns it.
    let edges = (previous ^^^ buttons) &&& (if p.Button = 0 then 3 else 2)
    if buttons &&& 4 = 0 then
        let click = previous &&& 4 <> 0 && not p.StickScroll
        p.StickScroll <- false
        p.StickX <- 0
        p.StickY <- 0
        struct (edges, dx, dy, 0, 0, click)
    else
        p.StickX <- p.StickX + dx
        p.StickY <- p.StickY + dy
        if abs p.StickX >= 5 || abs p.StickY >= 5 then p.StickScroll <- true
        let horizontal = p.StickX / 16
        let vertical = p.StickY / 16
        p.StickX <- p.StickX - horizontal * 16
        p.StickY <- p.StickY - vertical * 16
        struct (edges, 0, 0, horizontal, -vertical, false)
