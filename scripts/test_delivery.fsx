#load "compositor_fixture.fsx"

open DeliveryWire

let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let events reply =
    let rec decode n = if n = 0 then [] else (n &&& 15) :: decode (n >>> 4)
    decode (plan reply)

let display = Actor.create ()
let send op arg = display (request op 3 false arg)
let dragging op arg = display (request op 3 true arg)

// A full ring, two focus changes and multiple sizes before the next write.
send FocusIn 0 |> ignore
send FocusOut 0 |> events |> check "lost focus cancels unsent gain" [FocusOut]
send Configure 17 |> ignore
send Close 0 |> ignore
send FocusIn 0 |> ignore
let batch = send Configure System.Int32.MinValue
check "release before regain, then geometry and close" [FocusOut; FocusIn; Configure; Close] (events batch)
check "serial wraps without comparing generations" System.Int32.MinValue (serial batch)
check "waiting for focus" false (focusReady (status batch))
check "retry without writes" batch (send Retry 0)
check "independent display" 0L ((Actor.create ()) (request Retry 3 false 0))
check "independent surface" 0L (display (request Retry 4 false 0))

let partial = send Ack FocusOut
check "do not repeat accepted focus release" [FocusIn; Configure; Close] (events partial)
let smaller = send Ack FocusIn
check "allow input after focus receipt" true (focusReady (status smaller))
check "wake for smaller close" 7 (waitWords (status smaller) false)
let pending = send Ack Close
check "configure remains after close fits" [Configure] (events pending)
check "wake for configure" 11 (waitWords (status pending) false)
check "drag must not spin" 0 (waitWords (status pending) true)
let resize = dragging Configure 42
check "defer size during drag" [] (events resize)
check "hold new coordinates" true (configuring (status resize))
check "drag does not defer close" [Close] (events (dragging Close 0))
dragging Ack Close |> ignore
let released = send Retry 0
check "final size on release" [Configure] (events released)
check "final serial on release" 42 (serial released)
check "no stale wake" 0 (status (send Ack Configure))

for op in [Key; Motion; Axis; GrabMotion; Button] do
    let need = if op = GrabMotion || op = Button then 9 else 73
    check "closed endpoint" 0L (send op -1)
    check "one word short including frame length" 0L (send op (need - 1))
    check "exact space" 1L (send op need)

send Close 0 |> ignore
send Configure 43 |> ignore
send Reset 0 |> ignore
check "reused slot cannot receive old control" 0L (send Retry 0)
