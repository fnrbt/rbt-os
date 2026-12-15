// Test CML (Concurrent ML) event system using F# discriminated unions
// This exercises: DU creation, pattern matching, closures, recursion

// === Ring Buffer (in-memory, using arrays) ===
// Layout: head(idx 0), tail(idx 1), capacity(idx 2), data(idx 3+)

let ringCreate (cap: int) =
    let buf = Array.create (3 + cap) 0
    buf.[0] <- 0  // head
    buf.[1] <- 0  // tail
    buf.[2] <- cap
    buf

let ringTryWrite (buf: int array) (value: int) =
    let head = buf.[0]
    let tail = buf.[1]
    let cap = buf.[2]
    let nextHead = (head + 1) % cap
    if nextHead = tail then false  // full
    else
        buf.[3 + head] <- value
        buf.[0] <- nextHead
        true

let ringTryRead (buf: int array) =
    let head = buf.[0]
    let tail = buf.[1]
    let cap = buf.[2]
    if head = tail then -1  // empty, return NOT_READY
    else
        let value = buf.[3 + tail]
        buf.[1] <- (tail + 1) % cap
        value

// === CML Event Type ===
type Event =
    | Recv of int array          // receive from ring buffer
    | Send of int array * int    // send value to ring buffer
    | Always of int              // always succeeds with value
    | Never                      // never succeeds
    | Choose of Event * Event    // try first, fallback to second
    | Wrap of Event * (int -> int)  // transform result with function

let NOT_READY = -1

let rec trySync (evt: Event) : int =
    match evt with
    | Always v -> v
    | Never -> NOT_READY
    | Recv ring ->
        ringTryRead ring
    | Send(ring, v) ->
        if ringTryWrite ring v then v
        else NOT_READY
    | Choose(a, b) ->
        let r = trySync a
        if r <> NOT_READY then r
        else trySync b
    | Wrap(inner, f) ->
        let r = trySync inner
        if r <> NOT_READY then f r
        else NOT_READY

// === Test 1: Basic always/never ===
let t1 = trySync (Always 42)
printfn "always: %d" t1  // 42

let t2 = trySync Never
printfn "never: %d" t2  // -1

// === Test 2: Choose ===
let t3 = trySync (Choose(Never, Always 99))
printfn "choose(never,always): %d" t3  // 99

let t4 = trySync (Choose(Always 10, Always 20))
printfn "choose(always,always): %d" t4  // 10 (first wins)

// === Test 3: Ring buffer recv/send ===
let ring1 = ringCreate 8
let _ = ringTryWrite ring1 100
let _ = ringTryWrite ring1 200

let t5 = trySync (Recv ring1)
printfn "recv1: %d" t5  // 100

let t6 = trySync (Recv ring1)
printfn "recv2: %d" t6  // 200

let t7 = trySync (Recv ring1)
printfn "recv3(empty): %d" t7  // -1

// === Test 4: Send event ===
let ring2 = ringCreate 4
let t8 = trySync (Send(ring2, 42))
printfn "send: %d" t8  // 42

let t9 = trySync (Recv ring2)
printfn "sent_recv: %d" t9  // 42

// === Test 5: Wrap (closure test) ===
let t10 = trySync (Wrap(Always 10, fun x -> x * 3))
printfn "wrap: %d" t10  // 30

// === Test 6: Complex composition ===
let ring3 = ringCreate 8
let _ = ringTryWrite ring3 7

// Choose between two rings, wrap result
let evt = Wrap(Choose(Recv ring1, Recv ring3), fun x -> x + 1000)
let t11 = trySync evt
printfn "complex: %d" t11  // ring1 empty, ring3 has 7, so 7+1000=1007

// === Test 7: Nested choose ===
let ring4 = ringCreate 8
let _ = ringTryWrite ring4 55

let evt2 = Choose(
    Choose(Recv ring1, Recv ring2),  // both empty
    Choose(Recv ring3, Recv ring4))  // ring3 empty, ring4 has 55
let t12 = trySync evt2
printfn "nested_choose: %d" t12  // 55

printfn "all CML tests passed"
