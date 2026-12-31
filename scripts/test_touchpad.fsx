#load "../lib/protocols/Wire.fs"
#load "../lib/protocols/Input.protocol.fs"
#load "../lib/protocols/TouchpadWire.fs"
#load "../services/input/touchpad_gesture.fs"
#load "../services/input/TouchpadActor.fs"
#load "../models/hid/Core/Gesture.fs"

open FakeHid
open TouchpadGesture

let check message expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" message expected actual

let pad res =
    let p = padGesture ()
    padConfigure p (100 * res) (60 * res) res res
    p

let scan p ms button fingers =
    for (id,x,y) in fingers do padFinger p id x y
    padFinish p ms button

let motion tap edge wheel horizontal =
    { X = 0; Y = 0; Wheel = wheel; HWheel = horizontal; TapButton = tap; ButtonEdge = edge }

let quiet = motion -1 -1 0 0

// The same scripted contact streams as the LPSS/AMD and ELAN Linux oracles.
let run res (script: Script) =
    let p = pad res
    script.Frames
    |> List.groupBy (fun frame -> frame.Gesture)
    |> List.map (fun (label, frames) ->
        let events = ResizeArray<_>()
        let mutable x, y, h, w = 0, 0, 0, 0
        for frame in frames do
            for c in frame.Contacts do if c.Tip then padFinger p c.Id c.X c.Y
            let m = padFinish p (int64 frame.T) (if frame.Button then 1 else 0)
            if m.TapButton >= 0 then events.Add ("tap",m.TapButton)
            if m.ButtonEdge >= 0 then events.Add ("button",m.ButtonEdge)
            x <- x + m.X
            y <- y + m.Y
            h <- h + m.HWheel
            w <- w + m.Wheel
        printfn "%s: pointer=%d,%d wheel=%d,%d buttons=%A" label x y h w (List.ofSeq events)
        x,y,h,w,List.ofSeq events)

let laptop name res dx dy =
    let trace = Gesture.load (__SOURCE_DIRECTORY__ + "/../models/hid/harness/gestures/" + name + ".gesture")
    // Forwarded TrackPoint packets share the bus, not the touch scan clock.
    let touch, stick = trace.Frames |> List.partition (fun f -> f.Stick.IsNone)
    check name [ (0,0,0,0,["tap",0]); (0,0,0,-8,[]); (dx,dy,0,0,[]); (0,0,0,0,["button",1;"button",0]) ] (run res { trace with Frames = touch })
    let state = pad res
    let actual =
        stick |> List.map (fun f ->
            let packet = Option.get f.Stick
            stickFrame state packet.Buttons packet.Dx packet.Dy)
    let still = struct (0,0,0,0,0,false)
    let expected =
        if name = "elan" then
            [ struct (0,21,-17,0,0,false); struct (1,0,0,0,0,false); struct (0,-140,135,0,0,false)
              struct (3,0,0,0,0,false); struct (2,0,0,0,0,false); still
              struct (0,0,0,0,2,false); struct (0,0,0,1,0,false); still ]
        else []
    check (name + " forwarded stick") expected actual

laptop "basic" 12 933 -266
laptop "elan" 35 868 -320

let extra = Gesture.parse """
rate 8
tap2 600 300 dur=48 sep=240
wait 350
scroll2 300 400 360 0 dur=240 sep=240
wait 350
scroll2 600 500 0 -288 dur=240 sep=240
wait 350
drag 700 200 340 440 dur=320 button=1
"""
check "two-finger tap, both wheel axes and held drag"
    [ (0,0,0,0,["tap",1]); (0,0,10,0,[]); (0,0,0,8,[]); (-480,320,0,0,["button",1;"button",0]) ] (run 12 extra)

let p = pad 12
let step ms points = scan p ms 0 points
check "touchdown" quiet (step 0L [1,100,100])
check "jitter" quiet (step 8L [1,103,102])
check "one to two" quiet (step 16L [1,104,104; 3,344,104])
check "reordered fractional scroll" quiet (step 24L [3,344,134; 1,104,132])
check "centroid reaches a detent" { X = 0; Y = 0; Wheel = -1; HWheel = 0; TapButton = -1; ButtonEdge = -1 } (step 32L [1,104,141; 3,344,139])
check "two to one" quiet (step 40L [3,344,139])
check "replacement" quiet (step 48L [4,920,377])
check "moving gesture cannot tap" quiet (step 56L [])
check "new finger" quiet (step 64L [2,100,100])
check "new pair" quiet (step 72L [1,200,100; 2,100,100])
check "first finger lifts" quiet (step 80L [1,200,100])
check "staggered tap" { X = 0; Y = 0; Wheel = 0; HWheel = 0; TapButton = 1; ButtonEdge = -1 } (step 88L [])
check "stationary finger" quiet (step 96L [3,400,200])
check "hold is not a tap" quiet (step 600L [])
check "contact" quiet (step 700L [3,400,200])
p.Palm <- true
check "lost confidence" quiet (step 708L [])
check "palm lift" quiet (step 716L [])
check "two contacts" quiet (step 800L [0,200,300; 1,400,300])
check "pinch" quiet (step 808L [1,500,300; 0,100,300])
check "pinch is not a tap" quiet (step 816L [])
check "three contacts" quiet (step 900L [0,200,300; 1,400,300; 2,600,300])
check "extra contact lifts" quiet (step 908L [0,200,300; 1,400,300])
check "third contact inhibits tap" quiet (step 916L [])
let pressed = scan p 1000L 1 [0,110,550; 3,510,230]
check "thumb presses clickpad" 1 pressed.ButtonEdge
let dragging = scan p 1008L 1 [3,516,233; 0,110,550]
check "small drag is not a scroll" (8,4,0,0) (dragging.X,dragging.Y,dragging.Wheel,dragging.HWheel)
let crossing = scan p 1016L 1 [0,110,550; 3,516,560]
check "drag tracks same finger" (0,436) (crossing.X,crossing.Y)
let released = step 1024L []
check "drag release without a second tap" (0,-1) (released.ButtonEdge,released.TapButton)
check "tap starts" quiet (step 1200L [3,400,200])
padHidContact p 3 400 200 false false
check "confidence revoked on lift" quiet (step 1208L [])
check "unrelated contact" quiet (step 1300L [3,400,200])
padHidContact p 9 0 0 false false
check "unknown lift ignored" (motion 0 -1 0 0) (step 1308L [])
check "tap candidate" quiet (step 1400L [3,400,200])
check "move as second finger joins" quiet (step 1408L [3,450,200; 1,600,200])
check "movement cancels staggered tap" quiet (step 1416L [])
check "pair" quiet (step 1500L [0,200,300; 1,400,300])
check "move just as partner lifts" quiet (step 1508L [1,400,350])
check "not a two-finger tap" quiet (step 1516L [])
check "start before lost scan" quiet (step 1600L [3,400,200])
padDiscontinuity p
check "same ID after lost scan" quiet (step 1608L [3,900,400])
check "no tap after lost scan" quiet (step 1616L [])
check "new press" (motion -1 1 0 0) (scan p 1700L 1 [3,400,200])
padDiscontinuity p
check "release survives loss" (motion -1 0 0 0) (step 1708L [])

let scrolls = Gesture.parse """
rate 8
scroll2 500 150 48 360 dur=320 sep=240
wait 350
scroll2 800 300 -360 -48 dur=320 sep=240
wait 350
scroll2 400 400 180 -180 dur=240 sep=240
"""
check "predominantly vertical/horizontal and diagonal"
    [ (0,0,0,-10,[]); (0,0,-10,0,[]); (0,0,5,5,[]) ] (run 12 scrolls)

let anisotropic = padGesture ()
padConfigure anisotropic 4000 600 40 10
let pair ms x y = scan anisotropic ms 0 [0,x,y; 1,x + 800,y]
check "anisotropic landing" quiet (pair 0L 1000 100)
check "6:1 vertical despite raw count ratio" (motion -1 -1 -2 0) (pair 8L 1040 160)
check "turn doesn't replay drift" quiet (pair 16L 1130 160)
check "new horizontal detent" (motion -1 -1 0 1) (pair 24L 1160 160)
check "ELAN positive X/Y" (struct (3, 21, 17)) (elanStickPacket 0x83 0x80 0xff 0xa6 21 237)
check "ELAN negative X/Y" (struct (4, -25, -13)) (elanStickPacket 4 0x90 0x80 6 7 13)
check "ELAN button-only packet" (struct (2, 0, 0)) (elanStickPacket 2 0 0 0 12 99)
let stick = pad 12
let stickStep buttons x y = stickFrame stick buttons x y
check "press pad" (motion -1 1 0 0) (scan stick 0L 1 [])
check "stick left overlaps" (struct (0,0,0,0,0,false)) (stickStep 1 0 0)
check "pad releases first" quiet (scan stick 8L 0 [])
check "stick releases last" (struct (1,0,0,0,0,false)) (stickStep 0 0 0)
check "tap starts before stick use" quiet (scan stick 16L 0 [1,300,300])
check "stick motion" (struct (0,8,4,0,0,false)) (stickStep 0 8 4)
check "stick cancels pending tap" quiet (scan stick 24L 0 [])
check "fractional scroll" (struct (0,0,0,0,0,false)) (stickStep 4 0 9)
check "combined scroll" (struct (0,0,0,0,-1,false)) (stickStep 4 0 9)
check "no click after scroll" (struct (0,0,0,0,0,false)) (stickStep 0 0 0)

let stickCases =
    let scroll dx dy = [250,4,0,0] @ List.replicate 5 (12,4,dx,dy) @ [12,0,0,0]
    [ "stick-drag", [12,1,0,0; 12,1,-25,17; 12,0,0,0; 12,2,0,0; 12,0,0,0]
      "stick-click", [40,4,0,0; 12,0,0,0]
      "stick-vertical", scroll 0 -18
      "stick-horizontal", scroll 17 0 ]

// The production actor receives untrusted bytes, not pre-decoded contacts.
// Exercise a non-byte-aligned Y field split across protocol words.
module W = TouchpadWire

let send (step: int64 -> int64) bytes clock =
    for chunk in Array.chunkBySize 7 bytes do
        let mutable data = 0L
        for i in 0 .. chunk.Length - 1 do data <- data ||| (int64 chunk.[i] <<< (8 * i))
        check "report chunk" W.ack (step (W.chunk chunk.Length data))
    step clock

let hidStep = Actor.create ()
check "HID geometry" W.ack (hidStep (W.geometry 1 1216 680))
for index,offset,size in [0,0,8; 1,8,8; 2,16,1; 3,17,1; 4,18,1; 5,19,8; 6,27,16; 7,51,13] do
    check "HID layout" W.ack (hidStep (W.field index offset size))
check "HID configured" 12L (hidStep (W.resolution 12 12))
let packet now n stamp id x y flags =
    let data = int64 n ||| (int64 stamp <<< 8) ||| (int64 flags <<< 16) |||
               (int64 id <<< 19) ||| (int64 x <<< 27) ||| (int64 y <<< 51)
    send hidStep (Array.init 8 (fun i -> int (data >>> (8 * i)) &&& 255)) (W.hid now)

check "partial scan" W.partial (packet 0L 2 1 3 300 400 6)
let landed = packet 1L 0 1 5 600 400 6
check "hybrid landing" -1 (W.tap landed)
check "monitor first" (W.rawContact 3 1 1 300 400) (hidStep (W.contact 0))
check "monitor continuation" (W.rawContact 5 1 1 600 400) (hidStep (W.contact 1))
check "next scan" W.partial (packet 8L 2 2 5 564 472 6)
let scrolled = packet 9L 0 2 3 264 472 6
check "hybrid wheel" (true,-1,-2) (W.scrolling scrolled,W.motionX scrolled,W.motionY scrolled)
check "no tap after scroll" -1 (W.tap (packet 16L 0 3 0 0 0 0))
check "tap candidate" -1 (W.tap (packet 20L 1 4 1 120 220 6))
check "untrusted lift" -1 (W.tap (packet 24L 1 5 1 120 220 0))
check "new candidate" -1 (W.tap (packet 32L 1 6 3 120 220 6))
check "missing continuation" W.partial (packet 40L 2 7 3 120 220 6)
let dropped = packet 48L 0 8 0 0 0 0
check "changed scan discards tap" (W.droppedScan,-1) (dropped &&& W.droppedScan,W.tap dropped)
check "impossible count" W.badReport (packet 56L 11 9 0 0 0 0)
check "short payload cannot replay stale bytes" W.badReport (send hidStep [|1;0|] (W.hid 64L))

let native = Actor.create ()
check "ELAN geometry" W.ack (native (W.geometry 0 4095 2047))
check "ELAN resolution" 35L (native (W.resolution 35 35))
let elanData = Array.zeroCreate<int> 26
elanData.[0] <- 0x80
elanData.[1] <- 0x42
elanData.[2] <- 0x30
elanData.[3] <- 0x55
check "sparse ELAN slot" -1 (W.tap (send native elanData (W.elan 0L)))
check "ELAN axes" (W.rawContact 4 1 1 0x430 0x5aa) (native (W.contact 0))
let stickReply = native (W.stick 0xed1506ff8083L)
check "stick buttons and motion" (3,21,17) (W.bits stickReply 10 3L,W.signed stickReply 35 1024,W.signed stickReply 46 1024)
elanData.[0] <- 0
check "stick inhibits tap" -1 (W.tap (send native elanData (W.elan 8L)))
check "ELAN lift position" (W.rawContact 4 0 1 0x430 0x5aa) (native (W.contact 0))
check "ELAN lift emitted once" 0 (W.bits (send native elanData (W.elan 16L)) 4 15L)
check "stick releases" 3 (W.bits (native (W.stick 0L)) 10 3L)
check "short ELAN" W.badReport (send native [|0|] (W.elan 24L))

printfn "PASS: touchpad gestures"

// Export identical frames plus native semantic results to the Linux
// libinput guest. Compare directions and ordered button edges, not pixels
// or discrete wheel ticks against accelerated continuous distances.
let exportLinux path =
    use output = System.IO.File.CreateText path
    for trace in [Gesture.load (__SOURCE_DIRECTORY__ + "/../models/hid/harness/gestures/basic.gesture"); extra; scrolls] do
        for (label,frames),(x,y,h,w,events) in List.zip (List.groupBy (fun f -> f.Gesture) trace.Frames) (run 12 trace) do
            let edges =
                events |> List.map (function
                    | "tap",0 -> "Ll"
                    | "tap",1 -> "Rr"
                    | "button",1 -> "L"
                    | "button",0 -> "l"
                    | event -> failwithf "unsupported edge %A" event)
                |> String.concat ""
            fprintfn output "%s %d %d %d %d %s %d" label (sign x) (sign y) (sign h) (sign -w)
                (if edges = "" then "-" else edges) frames.Length
            for frame in frames do
                let down = List.filter (fun f -> f.Tip) frame.Contacts
                fprintf output "%d %d %d" (int trace.RateMs) (if frame.Button then 1 else 0) down.Length
                for finger in down do fprintf output " %d %d" finger.X finger.Y
                fprintfn output ""
    for label,frames in stickCases do
        let p = pad 12
        let mutable x,y,h,v = 0,0,0,0
        let mutable buttons = ""
        for _,b,dx,dy in frames do
            let struct (edges,mx,my,mh,mv,click) = stickFrame p b dx dy
            if edges &&& 1 <> 0 then buttons <- buttons + (if b &&& 1 <> 0 then "L" else "l")
            if edges &&& 2 <> 0 then buttons <- buttons + (if b &&& 2 <> 0 then "R" else "r")
            if click then buttons <- buttons + "Mm"
            x <- x + mx
            y <- y + my
            h <- h + mh
            v <- v - mv
        fprintfn output "%s %d %d %d %d %s %d" label (sign x) (sign y) (sign h) (sign v)
            (if buttons = "" then "-" else buttons) frames.Length
        for delay,b,dx,dy in frames do fprintfn output "%d %d %d %d" delay b dx dy

match fsi.CommandLineArgs with
| [| _; "--linux"; path |] -> exportLinux path
| [| _ |] -> ()
| _ -> failwith "usage: dotnet fsi scripts/test_touchpad.fsx [--linux FILE]"
