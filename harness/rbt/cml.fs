type Event =
    | Recv of int array
    | Send of int array * int
    | Always of int
    | Never
    | Choose of Event * Event
    | Wrap of Event * (int -> int)

let notReady = -1

// Ring layout: head, tail, capacity, then the data slots.
let ringCreate (capacity: int) =
    let ring = Array.zeroCreate<int> (3 + capacity)
    ring.[2] <- capacity
    ring

let ringTryWrite (ring: int array) (value: int) =
    let head = ring.[0]
    let nextHead = (head + 1) % ring.[2]
    if nextHead = ring.[1] then false
    else
        ring.[3 + head] <- value
        ring.[0] <- nextHead
        true

let ringTryRead (ring: int array) =
    let tail = ring.[1]
    if ring.[0] = tail then notReady
    else
        let value = ring.[3 + tail]
        ring.[1] <- (tail + 1) % ring.[2]
        value

let rec trySync (event: Event) : int =
    match event with
    | Always value -> value
    | Never -> notReady
    | Recv ring -> ringTryRead ring
    | Send (ring, value) -> if ringTryWrite ring value then value else notReady
    | Choose (first, second) ->
        let result = trySync first
        if result <> notReady then result else trySync second
    | Wrap (inner, transform) ->
        let result = trySync inner
        if result <> notReady then transform result else notReady

let main (offset: int) =
    let ring1 = ringCreate 8
    let wrote1 = ringTryWrite ring1 100
    let wrote2 = ringTryWrite ring1 200
    let recv1 = trySync (Recv ring1)
    let recv2 = trySync (Recv ring1)
    let empty = trySync (Recv ring1)

    let ring2 = ringCreate 4
    let sent = trySync (Send (ring2, 42))
    let received = trySync (Recv ring2)

    let ring3 = ringCreate 8
    let wrote3 = ringTryWrite ring3 7
    let composed = trySync (Wrap (Choose (Recv ring1, Recv ring3), fun (x: int) -> x + 1000 + offset))

    let ring4 = ringCreate 8
    let wrote4 = ringTryWrite ring4 55
    let nested = trySync (Choose (Choose (Recv ring1, Recv ring2), Choose (Recv ring3, Recv ring4)))

    let ring5 = ringCreate 2
    let first = trySync (Send (ring5, 4))
    let full = trySync (Send (ring5, 5))
    let drained = trySync (Recv ring5)
    let afterDrain = trySync (Send (ring5, 6))
    let wraparound = trySync (Recv ring5)

    if trySync (Always 42) = 42 && trySync Never = -1
       && trySync (Choose (Never, Always 99)) = 99
       && trySync (Choose (Always 10, Always 20)) = 10
       && wrote1 && wrote2 && recv1 = 100 && recv2 = 200 && empty = -1
       && sent = 42 && received = 42
       && trySync (Wrap (Always 10, fun (x: int) -> x * 3)) = 30
       && trySync (Wrap (Never, fun (x: int) -> x + 1)) = -1
       && wrote3 && composed = 1007 + offset
       && wrote4 && nested = 55 && trySync (Recv ring4) = -1
       && first = 4 && full = -1 && drained = 4 && afterDrain = 6 && wraparound = 6 then 0 else 1
