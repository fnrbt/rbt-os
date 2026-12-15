// Minimal test to reproduce NOT_READY value corruption
// Simulates: many function definitions before a DU type + literal binding

let com1 = 0x3F8

// A bunch of function definitions with nested if patterns (simulating msgBuf)
let mutable arenaBase = 0
let mutable arenaOff = 0
let mutable arenaEnd = 0
let freeLists : int[] = Array.zeroCreate 32

let align8 (n: int) = (n + 7) &&& ~~~7

let testAlloc (payloadSize: int) : int =
    let totalSize = align8 (8 + payloadSize)
    if totalSize <= 256 then
        let idx = totalSize / 8 - 1
        let head = freeLists.[idx]
        if head <> 0 then
            freeLists.[idx] <- ptrRead32 head
            ptrWrite32 head 1
            ptrWrite32 (head + 4) payloadSize
            head
        else
            if arenaOff + totalSize > arenaEnd then
                0
            else
                let addr = arenaOff
                arenaOff <- addr + totalSize
                ptrWrite32 addr 1
                ptrWrite32 (addr + 4) payloadSize
                addr
    else
        0

let testPayload (msg: int) = msg + 8
let testSize (msg: int) = ptrRead32 (msg + 4)
let testRefCount (msg: int) = ptrRead32 msg

let testAddRef (msg: int) =
    ptrWrite32 msg (ptrRead32 msg + 1)

let testRelease (msg: int) =
    let rc = ptrRead32 msg - 1
    if rc <= 0 then
        let totalSize = align8 (8 + ptrRead32 (msg + 4))
        if totalSize <= 256 then
            let idx = totalSize / 8 - 1
            ptrWrite32 msg freeLists.[idx]
            freeLists.[idx] <- msg
    else
        ptrWrite32 msg rc

let testWriteI32 (msg: int) (off: int) (v: int) =
    ptrWrite32 (msg + 8 + off) v

let testReadI32 (msg: int) (off: int) =
    ptrRead32 (msg + 8 + off)

let testWriteI64 (msg: int) (off: int) (v: int) =
    ptrWrite64 (msg + 8 + off) v

let testReadI64 (msg: int) (off: int) =
    ptrRead64 (msg + 8 + off)

// Now the DU type (like Event in kernel)
type Event =
    | Recv of int
    | Send of int * int
    | Always of int
    | Never
    | Choose of Event * Event
    | Wrap of Event * (int -> int)

let NOT_READY = -1

let rec trySync (evt: Event) : int =
    match evt with
    | Always v -> v
    | Never -> NOT_READY
    | Recv rb -> 0
    | Send(rb, v) -> 0
    | Choose(a, b) ->
        let r = trySync a
        if r <> NOT_READY then r
        else trySync b
    | Wrap(inner, f) ->
        let r = trySync inner
        if r <> NOT_READY then f r
        else NOT_READY

// Test
let v1 = trySync (Always 42)
printfn "Always: %d" v1

printfn "NOT_READY: %d" NOT_READY
let v2 = trySync Never
printfn "Never: %d" v2

let v3 = trySync (Choose(Never, Always 99))
printfn "Choose: %d" v3
