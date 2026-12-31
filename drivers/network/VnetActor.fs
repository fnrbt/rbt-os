module Actor

open VnetWire

// Project virtio-net link status onto hardware-agnostic Net contract enums.
let linkStateOf (up: bool) : Net.LinkState =
    if up then Net.LinkState.Up else Net.LinkState.Down

let defaultDuplex : Net.Duplex = Net.Duplex.Full

// A refused transition ends the conversation. A replacement worker must
// negotiate from scratch, never reuse a failed worker's route or features.
let create () =
    let mutable expected = configure
    let mutable modern = false
    let wanted = mac ||| status
    fun word ->
        let op = operation word
        let v = body word
        let mutable reply = 0L
        if expected <> 0 && op = expected then
            expected <- 0
            if op = configure && v <= 1L then
                modern <- v = 1L
                // VERSION_1 includes num_buffers even without mergeable RX.
                reply <- if modern then plan 12 wanted 1 else plan 10 wanted 0
                expected <- negotiated
            elif op = negotiated then
                let low = int v
                // Transitional devices may omit MAC. Modern devices must
                // acknowledge FEATURES_OK (including VERSION_1) and MAC.
                if v >>> 32 = 1L && low &&& ~~~wanted = 0 && (not modern || low &&& mac <> 0) then
                    reply <- tryMsix
                    expected <- msixResult
            elif op = msixResult && v = 0L then
                reply <- tryIntx
                expected <- intxResult
            elif (op = msixResult || op = intxResult) && v = 1L then
                reply <- setupQueues
                expected <- queues
            elif op = queues && v >>> 32 = 0L && v &&& 65535L <> 0L && v >>> 16 <> 0L then
                reply <- if modern then 15L else 7L
                expected <- driverStatus
            elif op = driverStatus && v <= 255L && v &&& 0xc4L = 4L then
                reply <- 1500L
                expected <- registered
            elif op = registered && v = 1L then
                reply <- serve
                expected <- stopping
            elif op = stopping && v = 1L then
                // Reset observed. Bound the stack handshake inside the
                // supervisor's four-second retirement deadline.
                reply <- 3000L
                expected <- unregistered
            elif op = unregistered && v = 1L then
                reply <- restart
        else expected <- 0
        message op reply
