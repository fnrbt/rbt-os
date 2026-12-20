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
      mutable Button: int }

let padGesture () =
    let none = { Id = -1; X = 0; Y = 0 }
    { UnitsX = 0; UnitsY = 0; Fingers = 0; First = none; Second = none; Palm = false
      Previous = 0; A = none; B = none; Start = 0L<ms>; Tap = 0; Moving = false
      RestX = 0; RestY = 0; Button = 0 }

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

let private moved (p: PadGesture) (a: PadFinger) (b: PadFinger) =
    abs (a.X - b.X) >= p.UnitsX || abs (a.Y - b.Y) >= p.UnitsY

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
    let edge = if button = p.Button then -1 else button
    let mutable tap = -1
    let mutable dx = 0
    let mutable dy = 0
    if p.Previous = 0 && n > 0 then
        p.Start <- now
        p.Tap <- n
    if button <> 0 || p.Button <> 0 || n > 2 || p.Palm || now - p.Start > 180L<ms> then p.Tap <- 0
    let same = n = p.Previous && p.First.Id = p.A.Id && (n = 1 || p.Second.Id = p.B.Id)
    if n = 0 then
        tap <- p.Tap - 1
        p.Tap <- 0
    elif n > 2 || not same then
        // A second finger can join a tap and either one can lift first. A
        // replacement without a lift must never inherit movement or a tap.
        if p.Tap > 0 && p.Previous > 0 then
            if n = 2 && p.Tap = 1 && (p.A.Id = p.First.Id || p.A.Id = p.Second.Id) then p.Tap <- 2
            elif n <> 1 || p.Previous <> 2 || (p.First.Id <> p.A.Id && p.First.Id <> p.B.Id) then p.Tap <- 0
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
        dx <- x
        dy <- y
        p.RestX <- rx
        p.RestY <- ry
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
