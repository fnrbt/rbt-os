module Delivery

open DeliveryWire

// One length word plus a 32-byte input record. Leave space for control
// transitions, button releases and the coordinates preceding each button.
let private admit op room =
    let reserve = if op = Button || op = GrabMotion then 0 else 64
    if room >= 9 + reserve then 1L else 0L

// Focus and close each take seven words. A close may fit even when the
// eleven-word configure ahead of it cannot be sent.
let private wake mask =
    if mask &&& (FocusOut ||| FocusIn ||| Close) <> 0 then 7
    elif mask &&& Configure <> 0 then 11
    else 0

let private prepend mask code tail =
    if mask &&& code = 0 then tail else (tail <<< 4) ||| code

let private reply mask resizing serial =
    let deferred = mask &&& ~~~Configure
    let ready = if resizing then deferred else mask
    let tail = prepend ready Configure (prepend ready Close 0)
    let actions = prepend ready FocusOut (prepend ready FocusIn tail)
    let snapshot = mask ||| (wake mask <<< 4) ||| (wake deferred <<< 8)
    int64 (snapshot ||| (actions <<< 12)) ||| (int64 serial <<< 32)

let create () =
    let slots = CompositWire.capacity
    let pending = Array.zeroCreate<int> slots
    let serials = Array.zeroCreate<int> slots
    fun control arg ->
        let op = control &&& 255
        let sid = (control >>> 8) &&& 255
        let resizing = control &&& 0x10000 <> 0
        if sid >= slots then 0L
        elif op >= Key && op <= Axis then admit op arg
        else
            let old = pending.[sid]
            let mask =
                match op with
                // Losing focus supersedes an unsent gain. Regaining focus
                // must never erase the release of held keys and buttons.
                | FocusOut -> (old &&& ~~~FocusIn) ||| FocusOut
                | FocusIn -> old ||| FocusIn
                | Configure ->
                    serials.[sid] <- arg
                    old ||| Configure
                | Close -> old ||| Close
                | Retry -> old
                | Ack -> old &&& ~~~arg
                | Reset ->
                    serials.[sid] <- 0
                    0
                | _ -> old
            pending.[sid] <- mask
            reply mask resizing serials.[sid]
