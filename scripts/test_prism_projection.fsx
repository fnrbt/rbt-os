// dotnet fsi --define:RBO_HOST scripts/test_prism_projection.fsx
// Tiling of fixed projections: the production layout, motion, seat, window
// planner and drawing program, for a host desktop and one nested in it. The
// native glue in gpu_comp.fs needs the kernel and is not loaded here.
#load "compositor_fixture.fsx"
#load "../os/rbo.fs"
#load "../os/managed_link.fs"
#load "../services/graphics/composit_image.fs"
#load "../lib/protocols/SceneClient.fs"
#load "../lib/protocols/FrameClient.fs"
#load "../../rbt-composit/src/Motion.fs"
#load "../../rbt-composit/src/PrismLayout.fs"

open Composit
open Composit.PrismLayout
module WM = CompositImage

let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

// Frame insets, and outer bounds to and from the client's own rectangle.
let left, title, border = 1, 28, 1
let outer (x, y, w, h) = bounds (x - left) (y - title) (w + left + border) (h + title + border)
let client (b: Bounds) = b.X + left, b.Y + title, b.W - left - border, b.H - title - border
let gap = 12
let minimumW, minimumH = 200 + left + border, 120 + title + border

let layout ws tiling area (windows: (Window * Bounds) list) =
    beginLayout ws tiling area gap
    for win, current in windows do includeProjection ws win current minimumW minimumH
    arrange ws
    windows |> List.map (fun (win, current) -> defaultArg (target win) current)
let layoutOne ws tiling area win current = layout ws tiling area [ win, current ] |> List.exactlyOne

/// Draw one window. Returns the rectangles copied from its buffer and those
/// which only show the matte, as (left, top, right, bottom).
let drawn desktop slot (x, y, w, h) (grantW, grantH) (screenW, screenH) =
    SceneClient.project desktop slot x y w h (viewportExtent w grantW) (viewportExtent h grantH)
        (DrawWire.Window ||| DrawWire.Opaque)
    SceneClient.paint desktop 0 0 0 0 screenW screenH |> ignore
    let read op = WM.invoke desktop (DrawWire.request op 0 0)
    let rec collect copies mattes =
        let word = read DrawWire.Next
        if word = 0L then List.rev copies, List.rev mattes
        else
            let a, b = read DrawWire.Origin, read DrawWire.End
            let box = int a, DrawWire.high a, int b, DrawWire.high b
            match DrawWire.opcode word with
            | DrawWire.Copy when DrawWire.index word = slot -> collect (box :: copies) mattes
            | DrawWire.Matte when DrawWire.index word = slot -> collect copies (box :: mattes)
            | _ -> collect copies mattes
    collect [] []

let desktop width height =
    let actor = Actor.create ()
    WM.invoke actor (SeatWire.request SeatWire.Sources 0 1) |> ignore
    WM.invoke actor (SeatWire.screen width height) |> ignore
    WM.map actor 0
    actor
let position (reply: int64) = int reply, DrawWire.high reply
let apply actor = position (WM.invoke actor (SeatWire.request SeatWire.Apply 0 0))

let hostSize, grant = (1280, 800), (1000, 700)
let hostArea = bounds 0 0 1280 800
let original = 200, 80, 1000, 700

// ---- Clipping ----

let testClipping () =
    let host = desktop 1280 800
    let ws, win = createWorkspace (), createWindow ()
    layoutOne ws false hostArea win (outer original) |> ignore
    snap win (outer original) (snapPreview ws 0 400 minimumW minimumH).Value
    let x, y, w, h as tile = client (layoutOne ws false hostArea win (outer original))
    check "left half" (13, 40, 620, 747) tile
    // Narrower than the grant and taller: one clipped 1:1 copy, one margin.
    check "clipped copy and margin" ([ 13, 40, 633, 740 ], [ 13, 740, 633, 787 ]) (drawn host 0 tile grant hostSize)
    check "viewport inside the grant" ([ 50, 60, 350, 260 ], []) (drawn host 0 (50, 60, 300, 200) grant hostSize)
    check "viewport around the grant" ([ 50, 60, 150, 140 ], [ 150, 60, 350, 140; 50, 140, 350, 260 ])
        (drawn host 0 (50, 60, 300, 200) (100, 80) hostSize)

    // The margin belongs to no client; the last granted row still does.
    let inside px py =
        ScenePolicy.contains x y (viewportExtent w (fst grant)) (viewportExtent h (snd grant)) px py
    check "granted row" true (inside 100 739)
    check "margin row" false (inside 100 740)
    check "clipped column" false (inside 633 100)

let testPointer () =
    check "origin" 0 (viewportPoint 13 620 1000 13)
    check "before the viewport" 0 (viewportPoint 13 620 1000 0)
    check "last visible pixel" 619 (viewportPoint 13 620 1000 632)
    check "clipped content is unreachable" 619 (viewportPoint 13 620 1000 1000)
    check "last granted pixel" 699 (viewportPoint 40 747 700 739)
    check "nothing beyond the grant" 699 (viewportPoint 40 747 700 740)
    check "offscreen origin" 140 (viewportPoint -40 1000 1000 100)
    check "empty grant" 0 (viewportPoint 0 300 0 50)
    check "empty viewport" 0 (viewportPoint 0 0 300 50)
    let lowest, highest = System.Int32.MinValue, System.Int32.MaxValue
    check "far beyond" 619 (viewportPoint lowest 620 1000 highest)
    check "far before" 0 (viewportPoint highest 620 1000 lowest)
    check "negative viewport" 0 (viewportPoint 0 lowest 1000 50)
    check "empty extent" 0 (viewportExtent 300 0)

// ---- Restoration ----

let testRestore () =
    // Also smaller than the layout's floor for tiles, and shrunk by the user.
    for rect in [ original; (300, 200, 100, 60); (300, 200, CompositWire.MinContent, CompositWire.MinContent) ] do
        for tiling in [ false; true ] do
            let ws, win = createWorkspace (), createWindow ()
            let before = outer rect
            let mutable current = layoutOne ws tiling hostArea win before
            check "tiled only when tiling" tiling (isTiled win)
            for edge in [ 0; 1279 ] do
                snap win current (snapPreview ws edge 400 minimumW minimumH).Value
                current <- layoutOne ws tiling hostArea win current
                check "snapped" true (isSnapped win)
            restore win
            current <- layoutOne ws tiling hostArea win current
            check "back to the tiles" tiling (isTiled win)
            current <- layoutOne ws false hostArea win current
            check (sprintf "%A restored exactly" rect) before current
            layoutOne ws false hostArea win current |> ignore
            check "restored once" None (target win)

let testDetach () =
    for tiling in [ false; true ] do
        let ws, win, other = createWorkspace (), createWindow (), createWindow ()
        let before, second = outer original, outer (100, 100, 320, 200)
        let arrangeBoth current =
            match layout ws tiling hostArea [ win, current; other, second ] with
            | [ a; _ ] -> a
            | _ -> failwith "window count"
        let mutable current = arrangeBoth before
        snap win current (snapPreview ws 0 400 minimumW minimumH).Value
        current <- arrangeBoth current
        check "clipped by the snap" 622 current.W
        detach win
        current <- arrangeBoth current
        check "own size again" before current
        check "floats" (false, false) (isTiled win, isSnapped win)
        check "the other window is unaffected" tiling (isTiled other)
        let dragged = outer (250, 60, 1000, 700)
        check "stays where it is dropped" dragged (arrangeBoth dragged)

    // From a tile, detaching is the same as floating it.
    let ws, win = createWorkspace (), createWindow ()
    let tile = layoutOne ws true hostArea win (outer original)
    detach win
    check "tile to float" (outer original) (layoutOne ws true hostArea win tile)

    // A client's real minimum still applies when it grew in the meantime.
    let ws, win = createWorkspace (), createWindow ()
    let place tiling minW =
        beginLayout ws tiling hostArea gap
        includeWindow ws win (bounds 100 100 250 200) minW 100
        arrange ws
        (target win).Value
    place true 200 |> ignore
    check "raised minimum" 400 (place false 400).W

    // An ordinary window's minimum is raised to the layout's floor and applies
    // to its floating size too. Only a projection returns to less.
    let untiled includeIt =
        let ws, win = createWorkspace (), createWindow ()
        for tiling in [ true; false ] do
            beginLayout ws tiling hostArea gap
            includeIt ws win (bounds 300 200 100 60) 50 40
            arrange ws
        target win
    check "ordinary small minimum" (Some (bounds 300 200 160 100)) (untiled includeWindow)
    check "projection below its minimum" (Some (bounds 300 200 100 60)) (untiled includeProjection)

// ---- Animation ----

let testAnimation () =
    let motion = Motion.create ()
    let clock = ref 1000L
    let step (x, y, w, h) =
        clock.Value <- clock.Value + 16L
        Motion.update motion clock.Value 1 x y w h true false false false
    let settle rect =
        let mutable frames = 0
        while step rect && frames < 400 do frames <- frames + 1
        check "settles" true (frames < 400)
    settle original
    let ws, win = createWorkspace (), createWindow ()
    layoutOne ws false hostArea win (outer original) |> ignore
    snap win (outer original) (snapPreview ws 0 400 minimumW minimumH).Value
    let x, _, _, _ as tile = client (layoutOne ws false hostArea win (outer original))
    let mutable between = 0
    for _ in 1 .. 6 do
        check "still moving" true (step tile)
        let shown = motion.XAxis.Value + motion.Slide.Value
        if shown < 200.0 && shown > float x then between <- between + 1
    check "passes through intermediate positions" true (between > 0)
    settle tile
    check "ends on the tile" (float x) (motion.XAxis.Value + motion.Slide.Value)

// ---- Slow presentation ----

// The captured Super+T: the window glides from x = 368 to its tile.
let floating, tiled = (368, 80, 600, 400), (45, 40, 1190, 740)

/// One step as the compositor takes it. Ready means a frame can be submitted.
let paced (motion: Motion.State) now ready dragging reduced (x, y, w, h) =
    let time = Motion.pace motion now dragging ready
    Motion.update motion time 1 x y w h true dragging false reduced

/// The same step on the actual clock.
let unpaced (motion: Motion.State) now dragging (x, y, w, h) =
    Motion.update motion now 1 x y w h true dragging false false

/// Position and velocity of every spring.
let springs (m: Motion.State) =
    [ m.XAxis; m.YAxis; m.WAxis; m.HAxis; m.FocusAxis; m.Scale; m.Fade; m.Slide ]
    |> List.map (fun a -> a.Value, a.Velocity)

/// A window at rest on rect, and the time of its last step.
let resting rect =
    let motion = Motion.create ()
    let mutable now = 1000L
    let mutable frames = 0
    while unpaced motion now false rect && frames < 400 do
        now <- now + 16L
        frames <- frames + 1
    check "at rest" true (frames < 400)
    motion, now

/// Presented positions must cover the primary travel, before any overshoot.
let checkTravel name (positions: float list) =
    let start, goal = 368.0, 45.0
    let travel = start - goal
    let substantial =
        positions
        |> List.takeWhile (fun x -> x > goal)
        |> List.filter (fun x -> x < start - 0.05 * travel && x > goal + 0.05 * travel)
    check (name + ": at least five intermediate positions") true (List.length substantial >= 5)
    for a, b in List.pairwise (start :: positions) do
        check (name + ": no jump") true (abs (a - b) < 0.25 * travel)

let testStalledDisplay () =
    // 19 Hz, then every present stalled for 400 ms.
    for gap in [ 53L; 400L ] do
        let motion, rest = resting floating
        let direct, _ = resting floating
        let mutable now = rest + gap
        let mutable clock = rest
        let mutable positions = []
        check "retarget moves" true (paced motion now true false false tiled)
        check "from where it was" 368.0 motion.XAxis.Value
        unpaced direct clock false tiled |> ignore
        let mutable active = true
        let mutable frames = 0
        while active && frames < 100 do
            now <- now + gap
            clock <- clock + 18L
            active <- paced motion now true false false tiled
            check "same activity" active (unpaced direct clock false tiled)
            // Each step is worth 18 ms, whatever the stall.
            check "bounded step" (springs direct) (springs motion)
            positions <- motion.XAxis.Value :: positions
            frames <- frames + 1
        checkTravel (sprintf "%d ms frames" gap) (List.rev positions)
        check "settles within its 750 ms" true (frames <= 42)
        check "ends on the tile" tiled (motion.X, motion.Y, motion.Width, motion.Height)

    // One stall leaves no debt: the next frames are worth their own time.
    let motion, rest = resting floating
    let direct, _ = resting floating
    paced motion rest true false false tiled |> ignore
    unpaced direct rest false tiled |> ignore
    let mutable now = rest
    let mutable clock = rest
    for elapsed, spent in [ 16L, 16L; 400L, 18L; 16L, 16L; 8L, 8L; 17L, 17L ] do
        now <- now + elapsed
        clock <- clock + spent
        paced motion now true false false tiled |> ignore
        unpaced direct clock false tiled |> ignore
        check "no catching up" (springs direct) (springs motion)

let testHealthyDisplay () =
    // 60 and 120 Hz in whole milliseconds: exactly the actual clock.
    for gaps in [ [ 16L; 17L; 17L ]; [ 8L; 8L; 9L ] ] do
        let motion, rest = resting floating
        let direct, _ = resting floating
        let mutable now = rest
        for _ in 1 .. 40 do
            for gap in gaps do
                now <- now + gap
                let active = unpaced direct now false tiled
                check "real-time activity" active (paced motion now true false false tiled)
                check "real time" (springs direct) (springs motion)
        check "real-time end" 45.0 motion.XAxis.Value

let testStalledParent () =
    // The production frame state decides when a step may be taken.
    let guest = desktop 1000 700
    let ready (now: int64) = FrameClient.poll guest (now * 1000L) true = 0L
    let notify (now: int64) event = FrameClient.notify guest (now * 1000L) event
    let motion, rest = resting floating
    let mutable now = rest
    let mutable positions = []
    let mutable active = paced motion now (ready now) false false tiled
    let mutable frames = 0
    while active && frames < 100 do
        // Alternate a frame in flight with a parent which takes no frame.
        let refused = frames % 2 = 1
        notify now (if refused then FrameWire.Blocked else FrameWire.Submitted) |> ignore
        let before = springs motion
        for _ in 1 .. 25 do
            now <- now + 16L
            check "parent is busy" false (ready now)
            check "stays active" true (paced motion now (ready now) false false tiled)
            check "no unseen steps" before (springs motion)
        let reply = notify now (if refused then FrameWire.Writable else FrameWire.Accepted)
        check "no host action" 0 (int reply)
        check "parent is ready" true (ready now)
        active <- paced motion now (ready now) false false tiled
        positions <- motion.XAxis.Value :: positions
        frames <- frames + 1
    checkTravel "hosted" (List.rev positions)
    check "hosted motion settles" true (frames <= 42)
    check "hosted end" 45.0 motion.XAxis.Value

let testBusyRetarget () =
    let motion, rest = resting floating
    let mutable now = rest
    paced motion now true false false tiled |> ignore
    for _ in 1 .. 3 do
        now <- now + 16L
        paced motion now true false false tiled |> ignore
    // Rapid toggles while the parent is busy keep position and velocity.
    let before = springs motion
    for i in 1 .. 101 do
        now <- now + 4L
        let target = if i % 2 = 1 then floating else tiled
        check "retargeted" true (paced motion now false false false target)
        check "keeps its momentum" before (springs motion)
    check "last target wins" 368.0 motion.XAxis.Target
    let mutable active = true
    let mutable frames = 0
    while active && frames < 100 do
        now <- now + 400L
        let from = motion.XAxis.Value
        active <- paced motion now true false false floating
        check "retarget does not jump" true (abs (motion.XAxis.Value - from) < 100.0)
        frames <- frames + 1
    check "retarget settles" (false, 368.0) (active, motion.XAxis.Value)

let testIdle () =
    let motion, rest = resting floating
    let before = springs motion
    for ready in [ true; false ] do
        check "idle needs no frames" false (paced motion (rest + 60000L) ready false false floating)
        check "idle stays put" before (springs motion)
    // Neither the idle time nor the wait for the parent counts.
    let now = rest + 120000L
    check "retarget after idle" true (paced motion now false false false tiled)
    check "no jump after idle" before (springs motion)
    paced motion (now + 400L) true false false tiled |> ignore
    check "first step after idle" true (motion.XAxis.Value < 368.0 && motion.XAxis.Value > 330.0)

    let reduced, rest = resting floating
    for ready, rect in [ false, tiled; true, floating ] do
        check "reduced motion does not animate" false (paced reduced (rest + 400L) ready false true rect)
        check "reduced motion is immediate" rect (reduced.X, reduced.Y, reduced.Width, reduced.Height)

    // A new surface starts its own clock, even behind a busy parent.
    let launched = Motion.create ()
    check "launch animates" true (paced launched 5000L false false false floating)
    check "launch clock" 5000L launched.Time

    // A workspace slide begins at its offset and waits there.
    let slid, rest = resting floating
    let now = rest + 5000L
    Motion.workspace slid now (-96)
    for later in [ 0L; 400L ] do
        check "slide is pending" true (paced slid (now + later) false false false floating)
        check "slide offset" (-96.0) slid.Slide.Value
    paced slid (now + 800L) true false false floating |> ignore
    check "slide advances one step" true (slid.Slide.Value > -96.0 && slid.Slide.Value < -80.0)

let testPacedDrag () =
    let at x = x, 80, 600, 400
    // A pointer drag ignores the parent and keeps the actual clock.
    for gap in [ 4L; 16L; 53L ] do
        let motion, rest = resting floating
        let direct, _ = resting floating
        let mutable now = rest
        for i in 1 .. 10 do
            now <- now + gap
            paced motion now false true false (at (368 + i * 12)) |> ignore
            unpaced direct now true (at (368 + i * 12)) |> ignore
            check "at the pointer" (float (368 + i * 12)) motion.XAxis.Value
            check "drag velocity" (springs direct) (springs motion)
        now <- now + gap
        paced motion now false false false (at 488) |> ignore
        unpaced direct now false (at 488) |> ignore
        check "release velocity" (springs direct) (springs motion)
        check "has momentum" true (motion.XAxis.Velocity > 0.0)
        // The fling waits for the parent, then continues.
        paced motion (now + 400L) false false false (at 488) |> ignore
        check "fling waits" 488.0 motion.XAxis.Value
        paced motion (now + 400L) true false false (at 488) |> ignore
        check "fling continues" true (motion.XAxis.Value > 488.0)

    // The time a pointer was held is real, not one bounded step.
    let motion, rest = resting floating
    for i in 1 .. 5 do
        paced motion (rest + int64 i * 16L) true true false (at (368 + i * 12)) |> ignore
    check "dragged" true (motion.XAxis.Velocity > 0.0)
    paced motion (rest + 480L) true false false (at 428) |> ignore
    check "held before release" 0.0 motion.XAxis.Velocity

// ---- Title drags in a nested desktop ----

/// Drag a fixed window of the guest by its title, with the pointer alone: no
/// key reaches either desktop. The guest is shown at viewport in the host.
/// Returns the guest window's outer bounds after the release.
let nestedDrag tiling viewport (releaseX, releaseY) =
    let host, guest = desktop 1280 800, desktop 1000 700
    let vx, vy, vw, vh = viewport
    let guestArea = bounds 0 0 1000 700
    let ws, win = createWorkspace (), createWindow ()
    let mutable current = layoutOne ws tiling guestArea win (outer (100, 100, 300, 200))
    let project frame =
        let x, y, w, h = client frame
        SceneClient.project guest 0 x y w h (viewportExtent w 300) (viewportExtent h 200)
            (DrawWire.Window ||| DrawWire.Decorated)
    project current

    let movePointer (x, y) =
        let px, py = apply host
        WM.invoke host (SeatWire.request SeatWire.RelativeX 0 (x - px)) |> ignore
        WM.invoke host (SeatWire.request SeatWire.RelativeY 0 (y - py)) |> ignore
        let hx, hy = apply host
        let gx = viewportPoint vx vw (fst grant) hx
        let gy = viewportPoint vy vh (snd grant) hy
        WM.invoke guest (SeatWire.parentPointer (gx <<< 8) (gy <<< 8)) |> ignore
        apply guest

    // Press on the guest's title bar, which is content to the host.
    let grab = vx + current.X + 60, vy + current.Y + 10
    check "press is content of the host window" true
        (ScenePolicy.contains vx vy (viewportExtent vw (fst grant)) (viewportExtent vh (snd grant)) (fst grab) (snd grab))
    check "guest pointer" (current.X + 60, current.Y + 10) (movePointer grab)
    let mutable from = current
    if tiling then
        detach win
        current <- layoutOne ws tiling guestArea win current
        from <- current
        project current
    SceneClient.beginDrag guest 0 0u false

    let px, py = movePointer (releaseX, releaseY)
    let area = struct (left, title, 1000 - left - border, 700 - title - border)
    let struct (x, y, _, _) = SceneClient.drag guest left title (1000 - left - border) (700 - title - border)
    let struct (status, x, y, w, h) =
        SceneClient.planWindow guest CompositWire.Move 0 0 (CompositWire.Desktop ||| CompositWire.Framed) 1000 700 area x y
    check "a drag only moves" CompositWire.MoveOnly status
    check "a drag keeps the size" (300, 200) (w, h)
    current <- outer (x, y, w, h)
    project current
    match snapPreview ws px py minimumW minimumH with
    | Some b ->
        snap win from b
        current <- layoutOne ws tiling guestArea win current
        check "snapped" true (isSnapped win)
        // And back, to the bounds from before the drag.
        let snapped = current
        restore win
        check "restores its float" (outer (100, 100, 300, 200)) (layoutOne ws tiling guestArea win current)
        snapped
    | None ->
        check "not snapped" false (isSnapped win)
        current

let testNested () =
    let leftHalf = 13, 40, 620, 747
    for tiling in [ false; true ] do
        for viewport in [ original; leftHalf ] do
            let vx, vy, _, _ = viewport
            let drag at = nestedDrag tiling viewport at
            check "guest left half" (bounds 12 12 482 676) (drag (0, 400))
            // The guest's right edge can only be reached while it is visible.
            let right: Bounds = drag (1279, 400)
            if viewport = original then check "guest right half" (bounds 506 12 482 676) right
            else check "no snap at a hidden right edge" (302, 229) (right.W, right.H)
            check "guest top edge" (bounds 12 12 976 676) (drag (vx + 300, 0))
            check "no snap in the middle" 302 (drag (vx + 400, vy + 300)).W
            check "no snap just inside the edge" 302 (drag (vx + 16, vy + 300)).W
            check "snap at the edge" 482 (drag (vx + 15, vy + 300)).W

// ---- Desktop revealed by a drag ----

/// Drag a large Spine window by its detached rail and repaint the damage. Whatever
/// the move uncovers must start from the desktop's themed background.
let testRevealed () =
    let screenW, screenH = 2560, 960
    let width, height = 1216, 800
    // Spine: a 30 pixel rail, half the 12 pixel layout gap, then a 2 pixel border.
    let rail = 30
    let left, top, border = rail + 6 + 2, 2, 2
    let area = struct (left, top, screenW - left - border, screenH - top - border)
    let frame (x, y) = x - left, y - top, x + width + border, y + height + border
    let holds (l, t, r, b) (l1, t1, r1, b1) = l <= l1 && t <= t1 && r >= r1 && b >= b1
    let meets (l, t, r, b) (l1, t1, r1, b1) = l < r1 && l1 < r && t < b1 && t1 < b
    // The first move overlaps the old position. The others leave it entirely.
    for (ox, oy), (dx, dy) in [ (400, 40), (180, 60); (60, 40), (1240, 60); (1320, 100), (-1260, -60) ] do
        let host = desktop screenW screenH
        let call op slot value = WM.invoke host (DrawWire.request op slot value)
        let project (x, y) =
            SceneClient.project host 0 x y width height width height
                (DrawWire.Window ||| DrawWire.Decorated ||| DrawWire.Opaque)
        let point (x, y) =
            let px, py = apply host
            WM.invoke host (SeatWire.request SeatWire.RelativeX 0 (x - px)) |> ignore
            WM.invoke host (SeatWire.request SeatWire.RelativeY 0 (y - py)) |> ignore
            check "pointer" (x, y) (apply host)
        // The instructions which repaint a box, and the window pixels they copy.
        let paint (l, t, r, b) =
            let plan = SceneClient.paint host 0 (DrawWire.Alpha ||| DrawWire.ApplicationDesktop) l t r b
            check "background is visible" true (plan &&& CompositWire.background <> 0L)
            let rec collect ops copies =
                let word = call DrawWire.Next 0 0
                if word = 0L then List.rev ops, List.rev copies
                else
                    let op = DrawWire.opcode word
                    let a, z = call DrawWire.Origin 0 0, call DrawWire.End 0 0
                    let copied = int a, DrawWire.high a, int z, DrawWire.high z
                    collect (op :: ops) (if op = DrawWire.Copy then copied :: copies else copies)
            collect [] []

        project (ox, oy)
        let grabX, grabY = ox - left + rail / 2, oy + 60
        point (grabX, grabY)
        SceneClient.beginDrag host 0 0u false
        point (grabX + dx, grabY + dy)
        let struct (areaX, areaY, areaW, areaH) = area
        let struct (x, y, _, _) = SceneClient.drag host areaX areaY areaW areaH
        let struct (status, nx, ny, w, h) =
            SceneClient.planWindow host CompositWire.Move 0 0 (CompositWire.Desktop ||| CompositWire.Framed)
                screenW screenH area x y
        check "the window only moves" (CompositWire.MoveOnly, width, height) (status, w, h)
        check "by the pointer's distance" (ox + dx, oy + dy) (nx, ny)
        project (nx, ny)

        // Damage as the compositor reports it: one box if the positions overlap.
        for op, value in [ DrawWire.InsetLeft, left; DrawWire.InsetTop, top; DrawWire.InsetBorder, border ] do
            call op 0 value |> ignore
        let damage (l, t, r, b) =
            SceneClient.damage host l t r b
            let across = call DrawWire.ClipX DrawWire.Framed screenW
            let down = call DrawWire.ClipY DrawWire.Framed screenH
            int across, int down, DrawWire.high across, DrawWire.high down
        let damaged =
            if abs dx < width && abs dy < height then
                [ damage (min ox nx, min oy ny, max ox nx + width, max oy ny + height) ]
            else [ damage (ox, oy, ox + width, oy + height); damage (nx, ny, nx + width, ny + height) ]
        let covers area = List.exists (fun part -> holds part area) damaged
        check "old position is repainted" true (covers (frame (ox, oy)))
        check "new position is repainted" true (covers (frame (nx, ny)))

        let window = nx, ny, nx + width, ny + height
        for part in damaged do
            let ops, copies = paint part
            if holds part window then
                check "wallpaper, window, frame" [ DrawWire.ThemeClear; DrawWire.Copy; DrawWire.Chrome ] ops
                check "copied at the new position" [ window ] copies
            else
                check "wallpaper below the frame" [ DrawWire.ThemeClear; DrawWire.Chrome ] ops
                check "nothing copied to the old position" [] copies

        let oldRail = ox - left, oy - top, ox - left + rail, oy - top + 200
        let oldContent =
            if dx > 0 then ox, oy, min (ox + width) (nx - left), oy + height
            else max ox (nx + width + border), oy, ox + width, oy + height
        for revealed in [ oldRail; oldContent ] do
            check "revealed area is repainted" true (covers revealed)
            check "revealed area is outside the new frame" false (meets revealed (frame (nx, ny)))
            let ops, copies = paint revealed
            check "revealed area starts from the wallpaper" DrawWire.ThemeClear (List.head ops)
            check "revealed area has no window pixels" [] copies

testClipping ()
testPointer ()
testRestore ()
testDetach ()
testAnimation ()
testStalledDisplay ()
testHealthyDisplay ()
testStalledParent ()
testBusyRetarget ()
testIdle ()
testPacedDrag ()
testNested ()
testRevealed ()
printfn "prism projections: clipping, pointer, restore, motion, slow presentation, nested title snaps and revealed desktop passed"
