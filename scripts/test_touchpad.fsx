#load "../os/units.fs"
#load "../os/touchpad_gesture.fs"
#load "../fakehid/Core/Gesture.fs"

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
    padFinish p (ms * 1L<ms>) button

let quiet = { X = 0; Y = 0; Wheel = 0; HWheel = 0; TapButton = -1; ButtonEdge = -1 }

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
            let m = padFinish p (int64 frame.T * 1L<ms>) (if frame.Button then 1 else 0)
            if m.TapButton >= 0 then events.Add ("tap",m.TapButton)
            if m.ButtonEdge >= 0 then events.Add ("button",m.ButtonEdge)
            x <- x + m.X
            y <- y + m.Y
            h <- h + m.HWheel
            w <- w + m.Wheel
        printfn "%s: pointer=%d,%d wheel=%d,%d buttons=%A" label x y h w (List.ofSeq events)
        x,y,h,w,List.ofSeq events)

let laptop name res dx dy =
    let trace = Gesture.load (__SOURCE_DIRECTORY__ + "/../fakehid/harness/gestures/" + name + ".gesture")
    check name [ (0,0,0,0,["tap",0]); (0,0,0,-8,[]); (dx,dy,0,0,[]); (0,0,0,0,["button",1;"button",0]) ] (run res trace)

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
printfn "PASS: touchpad gestures"
