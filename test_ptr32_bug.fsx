// Reproduce ptrWrite32/ptrRead32 bug: ring buffer head/tail corruption
// Uses objAddr on an array to get raw memory on Linux

// Ring buffer in raw memory using ptrWrite32/ptrRead32
// Layout: [head:i32, tail:i32, cap:i32, pad:i32, data[0]:i32, data[1]:i32, ...]

let rbCreate (cap: int) =
    // Allocate array large enough, use its raw memory
    let buf = Array.zeroCreate ((16 + cap * 4) / 8 + 1)
    let addr = objAddr buf + 16  // skip array header
    ptrWrite32 addr 0         // head
    ptrWrite32 (addr + 4) 0   // tail
    ptrWrite32 (addr + 8) cap // capacity
    ptrWrite32 (addr + 12) 0  // padding
    addr

let rbWrite (rb: int) (value: int) =
    let head = ptrRead32 rb
    let tail = ptrRead32 (rb + 4)
    let cap = ptrRead32 (rb + 8)
    let mask = cap - 1
    let nextHead = (head + 1) &&& mask
    if nextHead = tail then 0
    else
        ptrWrite32 (rb + 16 + head * 4) value
        ptrWrite32 rb nextHead
        1

let rbRead (rb: int) =
    let head = ptrRead32 rb
    let tail = ptrRead32 (rb + 4)
    if head = tail then -1
    else
        let cap = ptrRead32 (rb + 8)
        let mask = cap - 1
        let value = ptrRead32 (rb + 16 + tail * 4)
        ptrWrite32 (rb + 4) ((tail + 1) &&& mask)
        value

// --- Test WITHOUT DU type ---
let rb1 = rbCreate 16
let _ = rbWrite rb1 100
let _ = rbWrite rb1 200

let h1 = ptrRead32 rb1
let t1 = ptrRead32 (rb1 + 4)
printfn "before read: head=%d tail=%d" h1 t1

let v1 = rbRead rb1
let h2 = ptrRead32 rb1
let t2 = ptrRead32 (rb1 + 4)
printfn "read1=%d head=%d tail=%d" v1 h2 t2

let v2 = rbRead rb1
let h3 = ptrRead32 rb1
let t3 = ptrRead32 (rb1 + 4)
printfn "read2=%d head=%d tail=%d" v2 h3 t3

// --- Now add a DU type and test again ---
type Event =
    | Recv of int
    | Always of int
    | Never
    | Choose of Event * Event

let NOT_READY = -1

let rec trySync (evt: Event) : int =
    match evt with
    | Always v -> v
    | Never -> NOT_READY
    | Recv ring -> rbRead ring
    | Choose(a, b) ->
        let r = trySync a
        if r <> NOT_READY then r
        else trySync b

let rb2 = rbCreate 16
let _ = rbWrite rb2 300
let _ = rbWrite rb2 400

let h4 = ptrRead32 rb2
let t4 = ptrRead32 (rb2 + 4)
printfn "after DU, before read: head=%d tail=%d" h4 t4

let v3 = trySync (Recv rb2)
let h5 = ptrRead32 rb2
let t5 = ptrRead32 (rb2 + 4)
printfn "cml read1=%d head=%d tail=%d" v3 h5 t5

let v4 = trySync (Recv rb2)
let h6 = ptrRead32 rb2
let t6 = ptrRead32 (rb2 + 4)
printfn "cml read2=%d head=%d tail=%d" v4 h6 t6
