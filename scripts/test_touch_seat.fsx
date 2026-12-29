// dotnet fsi scripts/test_touch_seat.fsx
//
// The production capture bookkeeping with real surface leases, seat scaling and
// viewport clipping. Delivery needs the kernel and is not covered here.
#load "../lib/protocols/composit_wire.fs"
#load "../lib/protocols/LeaseWire.fs"
#load "../lib/protocols/SeatWire.fs"
#load "../user/compositor/SurfaceLease.fs"
#load "../user/compositor/Seat.fs"
#load "../../rbt-composit/src/ScenePolicy.fs"
#load "../../rbt-composit/src/PrismLayout.fs"
#load "../drivers/input/touchscreen.fs"
#load "../lib/graphics/TouchSeat.fs"

open Composit
open TouchSeat

let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let leases = SurfaceLease.create CompositWire.capacity
let lease op arg = int (SurfaceLease.dispatch leases op arg 0)
let show () =
    let surface = lease LeaseWire.Allocate 0
    surface, lease LeaseWire.Token surface
/// A contact of device 0 on lane 0.
let press seat kind slot (surface, token) = start seat kind 0 0 slot surface token

let a = show ()
let b = show ()

// ---- two desktops ----------------------------------------------------------------

let two = create ()
let free = mayFocus two (fst a) (fst b)
let left = press two Native 0 a
let kept = mayFocus two (fst a) (fst a), mayFocus two (fst a) (fst b), mayFocus two (fst a) -1
let right = press two Native 1 b
check "both are captured" (fst a, fst b) ((contact two left).Surface, (contact two right).Surface)
check "each desktop names its own contacts" (contact two left).Id (contact two right).Id
check "the first DOWN may take the focus, the second may not" (true, (true, false, false)) (free, kept)
check "native contacts leave the primary button free" -1 (primary two)
release two left
check "the other contact still pins the focus" false (mayFocus two (fst a) (fst b))
owe two right Up 0L
check "a finished contact does not, even unsent" true (mayFocus two (fst a) (fst b))

// ---- crossing an edge, and clipping ----------------------------------------------

// Two desktops share the edge at 200. The left one starts off screen and shows only
// part of its grant. The right one has a margin around a smaller grant.
let inside origin viewport grant x =
    ScenePolicy.contains origin 0 (PrismLayout.viewportExtent viewport grant) 1 x 0
let inLeft, inRight = inside -50 250 400, inside 200 300 100
check "the edge belongs to one desktop" [ (true, false); (false, true) ] [ for x in [ 199; 200 ] -> (inLeft x, inRight x) ]
check "a margin belongs to none" (true, false) (inRight 299, inRight 300)

let crossing = create ()
let finger = press crossing Native 0 a
place crossing finger (PrismLayout.viewportPoint -50 250 400 260) 0
let c = contact crossing (find crossing 0 0 0)
check "over the neighbour it stays, on the last shown pixel" (fst a, 249) (c.Surface, c.X)
check "and is clipped again by the next nest" 99 (PrismLayout.viewportPoint 100 300 100 c.X)

// ---- scaling ---------------------------------------------------------------------

let struct (seat, _) = Seat.create ()
seat SeatWire.Sources 0 1 |> ignore
for extent in [ 1; 2; 1080; 4096 ] do
    seat SeatWire.Screen extent extent |> ignore
    for value in [ -1; 0; 1; Full / 2; Full / 2 + 1; Full - 1; Full; Full + 1 ] do
        seat SeatWire.AbsoluteX 0 value |> ignore
        check "touch and pointer agree" (int (seat SeatWire.Apply 0 0)) (pixel extent value)
check "an empty output" 0 (pixel 0 Full)

// ---- identities ------------------------------------------------------------------

let many = create ()
let same = [ for lane, device in [ 0, 0; 0, 1; 1, 0 ] -> start many Native lane device 3 (fst a) (snd a) ]
check "one slot on two lanes and two devices is three contacts" 3
    (List.distinct [ for i in same -> (contact many i).Id ]).Length
check "a second DOWN" -1 (press many Native 3 b)
check "keeps the first capture" (fst a) (contact many (find many 0 0 3)).Surface
for i in 0 .. Capacity - 1 do if onLane many i 0 then release many i
check "a lane ends only its own" (-1, -1, same.[2]) (find many 0 0 3, find many 0 1 3, find many 1 0 3)

// ---- the primary button ----------------------------------------------------------

let button = create ()
let held = press button Primary 0 a
let native = press button Native 1 b
check "neither a window nor the panel gets a second one" (-1, -1) (press button Primary 2 b, press button Panel 2 (-1, -1))
check "the first keeps it" held (primary button)
blur button (fst b)
check "another window lost the focus" held (primary button)
blur button (fst a)
check "a blurred window is not pressed again by a late MOVE" (-1, -1) (primary button, find button 0 0 0)
check "but nested contacts go on" native (find button 0 0 1)
let menu = press button Panel 3 (-1, -1)
blur button (fst a)
check "a panel press is not the window's" menu (primary button)
release button menu
check "the button is free again" true (press button Primary 4 a >= 0)

// ---- a blocked terminal ----------------------------------------------------------

let blocked = create ()
let ends2 = [ press blocked Native 0 a; press blocked Native 1 a ]
let other = press blocked Native 2 b
for i in ends2 do owe blocked i Up 0L
owe blocked other Cancel 0L
let bit surface = 1 <<< fst surface
check "each surface waits" (bit a ||| bit b) (owed blocked)
let next = press blocked Native 0 a
check "the source slot is free, the names are not" 3
    (List.distinct [ for i in next :: ends2 -> (contact blocked i).Id ]).Length
release blocked ends2.[0]
check "one of two sent" (bit a ||| bit b) (owed blocked)
release blocked ends2.[1]
check "both sent" (bit b) (owed blocked)
drop blocked (fst b)
check "nobody left to tell" 0 (owed blocked)

// ---- a revoked lease and its reused slot -----------------------------------------

let reused = create ()
let stale = [ press reused Native 0 b; press reused Native 1 b; press reused Native 2 a ]
owe reused stale.[1] Up 0L
lease LeaseWire.Release (fst b) |> ignore
let replacement = show ()
check "same slot, new lease" (true, true) (fst replacement = fst b, snd replacement <> snd b)
// Nobody dropped the old entries. The new lease must not inherit them.
let fresh = press reused Native 3 replacement
check "old contacts are gone, with what they were owed" (-1, 0) (find reused 0 0 0, owed reused)
check "other surfaces keep theirs" stale.[2] (find reused 0 0 2)
drop reused (fst replacement)
release reused stale.[2]
check "nothing is counted twice" (-1, true) (find reused 0 0 3, mayFocus reused (fst a) (fst b))
check "no lease, no capture" -1 (press reused Native 4 (fst b, -1))

// ---- frames ----------------------------------------------------------------------

let frames = create ()
let c1 = show ()
let hold part kind slot target =
    let index = press frames kind slot target
    if index >= 0 && kind = Chrome then grip frames index part 10 20 1 2 300 200
    index
let title = hold Title Chrome 0 a
let corner = hold (Border + 9) Chrome 1 c1
check "each surface has its own" (title, corner, -1) (chrome frames (fst a), chrome frames (fst c1), chrome frames -1)
check "a title moves, a border resizes" [ (true, false); (true, true) ]
    [ for s, _ in [ a; c1 ] -> (dragging frames s, resizing frames s) ]
check "a title and a border rest" (true, true) (resting frames (fst a), resting frames (fst c1))
(contact frames title).Moved <- true
check "each until it moves" (false, true) (resting frames (fst a), resting frames (fst c1))
check "only a border has edges" [ 0; 0; 0; 0; 1; 10 ]
    (List.map edges [ CloseButton; MaximizeButton; MinimizeButton; Title; Border + 1; Border + 10 ])
check "nobody else gets a held surface" [ -1; -1; -1 ] [ for kind in [ Chrome; Native; Primary ] -> hold Title kind 2 a ]
check "the button stays free, the focus stays put" (-1, false, true)
    (primary frames, mayFocus frames (fst a) (fst c1), mayFocus frames (fst a) (fst a))
blur frames (fst a)
check "a frame does not need the focus" title (chrome frames (fst a))
release frames title
check "the other one still pins it" (-1, false) (chrome frames (fst a), mayFocus frames (fst a) (fst c1))
let content = hold NoPart Native 0 a
check "touched content keeps its frame" -1 (hold Title Chrome 3 a)
owe frames content Up 0L
let again = hold CloseButton Chrome 3 a
check "a finished contact does not, and a button drags nothing" (true, false) (again >= 0, dragging frames (fst a))
lease LeaseWire.Release (fst c1) |> ignore
let c2 = show ()
check "same slot, new lease again" (fst c1) (fst c2)
let renewed = hold Title Chrome 4 c2
check "a new lease ends the old hold" (-1, renewed, false)
    (find frames 0 0 1, chrome frames (fst c2), resizing frames (fst c2))
drop frames (fst c2)
drop frames (fst a)
check "nothing is held" (-1, -1, true) (chrome frames (fst c2), chrome frames (fst a), mayFocus frames (fst a) (fst c2))

// ---- capacity and malformed words ------------------------------------------------

let full = create ()
for i in 0 .. Capacity - 1 do press full Native i a |> ignore
check "every contact has its own name" Capacity
    (List.distinct [ for i in 0 .. Capacity - 1 -> (contact full i).Id ]).Length
check "a refused press holds nothing" (-1, -1) (press full Primary Capacity b, primary full)
release full 4
check "a freed entry serves again" 4 (press full Primary Capacity b)

for word in [ -1; pack 0 (Down - 1); pack 0 (Cancel + 1); pack Capacity Down; pack 0 (Down + 256) ] do
    check "malformed contact" false (packedValid word)
check "largest contact" (true, Capacity - 1, Cancel)
    (let word = pack (Capacity - 1) Cancel in packedValid word, packedId word, packedPhase word)

printfn "touch seat: focus, capture, primary button, leases, frames, clipping and backpressure PASS"
