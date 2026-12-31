module Actor

open EcWire

// Project EC query codes onto the hardware-agnostic PowerPolicy contract.
let toPowerEvent (code: int) : PowerPolicy.Response =
    PowerPolicy.Response.Event (PowerPolicy.PlatformEvent.EcQuery, 0, code)

type private Queue = { Codes: int[]; mutable Head: int; mutable Count: int }

let private pending q =
    if q.Count = 0 then 0L else snapshot q.Count q.Codes.[q.Head]

let create () =
    let q = { Codes = Array.zeroCreate capacity; Head = 0; Count = 0 }
    fun word ->
        if word > 0x100L && word < 0x1ffL && q.Count < capacity then
            q.Codes.[(q.Head + q.Count) % capacity] <- int word &&& 255
            q.Count <- q.Count + 1
            pending q
        elif q.Count > 0 && word = delivered q.Codes.[q.Head] then
            q.Head <- (q.Head + 1) % capacity
            q.Count <- q.Count - 1
            pending q
        elif word = discard then
            q.Head <- 0
            q.Count <- 0
            0L
        elif word >= 0x400L && word <= 0x407L then
            // A failed registration is not permission to take the SCI
            // while the ACPI service is still using it.
            if word &&& 2L <> 0L then
                if word &&& 1L <> 0L then viaAcpi else disabled
            elif word &&& 4L <> 0L then viaSci
            else disabled
        elif word >= 0x50000L && word <= 0x5ffffL then
            let address = (int word >>> 8) &&& 255
            let bits = int word &&& 255
            let bytes = (bits + 7) / 8
            if bits < 1 || bits > 64 || address + bytes > 256 then -1L else int64 bytes
        else -1L
