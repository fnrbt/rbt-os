module IntelDisplayHost

module W = IntelDisplayWire

// Boot discovery and then the GPU proc exclusively own the Intel modeset
// path (including AUX scratch). Keep the permanent instance across that
// handover, never a reference into either proc's moving heap.
let mutable private entry = 0L
let mutable private record = 0L
let mutable private context = 0L

let private bind () =
    match rtActorOpen 8 with
    | None -> false
    | Some instance ->
        let struct (e, r, c) = rtActorToken instance
        record <- r
        context <- c
        entry <- e
        true

let call op slot payload =
    if slot < 0 || slot >= 8 || W.body payload <> payload || (entry = 0L && not (bind ())) then 0L
    else
        let reply = rtActorInvoke entry record context (W.message op slot payload)
        if W.operation reply = op && W.connector reply = slot then W.body reply else 0L

let addTiming slot count clk ha hss hse ht va vss vse vt flags =
    if clk <= 0 || flags < 0 || flags > 7 ||
       (ha ||| hss ||| hse ||| ht ||| va ||| vss ||| vse ||| vt) &&& ~~~0x3ffff <> 0 then 0
    elif call W.horizontal slot (W.axis ha hss hse) <> 1L ||
         call W.vertical slot (W.axis va vss vse) <> 1L ||
         call W.totals slot (W.dimensions ht vt) <> 1L then 0
    else int (call W.addMode slot (W.timing clk flags count))
