module RbtMsgcapCheck

let private localChecks () =
    let live0 = msgLiveCount ()
    let h = msgAlloc 16
    if h = 0 then kernelPanic "msgcap local allocation"
    msgWriteI32 h 0 0x1234
    msgWriteI32 h 12 0x5678
    let rt = msgReadI32 h 0 = 0x1234 && msgReadI32 h 12 = 0x5678 && msgSize h = 16
    let range = not (kIsNull (msgAtK h 0 16)) && kIsNull (msgAtK h 12 8) && kIsNull (msgAtK h (-1) 1)
    let bad0 = msgInvalidCount ()
    msgRelease h
    let stale = msgValid h = 0 && kIsNull (msgAtK h 0 4) && msgInvalidCount () > bad0
    let h2 = msgAlloc 16
    let reuse = h2 > 0x10000 && h2 <> h && msgValid h2 = 1 && msgValid h = 0
    msgRelease h2
    rt, stale, reuse, range && msgLiveCount () = live0

let private ringChecks () =
    let r = ringCreate 8
    let bad0 = ringBadCount
    let empty = r >= 0x10000 && ringCapacity r = 8 && ringUsed r = 0
    let roundtrip = ringTryWrite r 7 = 1 && ringUsed r = 1 && ringTryRead r = 7 && ringTryRead r = -1
    let forged = r ^^^ 0x10000
    let denied = ringTryRead forged = -1 && ringTryWrite forged 1 = 0 && ringBadCount = bad0 + 2
    let invalid = ringTryRead 0x1234 = -1 && ringCapacity 0 = 0
    ringFree r
    let r2 = ringCreate 8
    let reuse = r2 <> r && ringCapacity r = 0 && ringCapacity r2 = 8
    ringFree r2
    empty && roundtrip && denied && invalid && reuse

let private send (ring: int) =
    for i in 0 .. 499 do
        let m = msgAlloc 64
        if m = 0 then kernelPanic "msgcap IPC allocation"
        msgWriteI32 m 0 i
        msgWriteI32 m 60 (i * 7)
        while ringTryWriteWake ring m = 0 do yield_ ()

let private receive (ring, sender, live0, bad0, rt, stale, reuse, range, ringh) =
    let mutable good = 0
    for i in 0 .. 499 do
        let m = sync (Recv ring) 0
        if msgValid m = 1 then
            let valid = msgSize m = 64 && msgReadI32 m 0 = i && msgReadI32 m 60 = i * 7
            msgRelease m
            if valid && msgValid m = 0 then good <- good + 1
    while procSerialAlive sender = 1 do yield_ ()
    ringFree ring
    // Other kernel services can have requests in flight on this CPU. Every
    // test handle was checked after release; also require the global baseline
    // to return once unrelated requests have drained.
    let deadline = deadlineInMs 5000L<ms>
    while msgLiveCount () <> live0 && not (deadlinePassed deadline) do delayUs 1000
    putS "[MSGCAP-T] rt="; putd (if rt then 1 else 0)
    putS " stale="; putd (if stale then 1 else 0)
    putS " reuse="; putd (if reuse then 1 else 0)
    putS " range="; putd (if range then 1 else 0)
    putS " ringh="; putd (if ringh then 1 else 0)
    putS " xproc="; putd good
    putS " bad="; putd (msgInvalidCount () - bad0)
    putS " leak="; putd (msgLiveCount () - live0)
    nl ()

let private run ready =
    // This fixture owns its observation connection; it needs no AML grant.
    acpiAwaitReady ready deadlineNever |> ignore
    let rt, stale, reuse, range = localChecks ()
    let ringh = ringChecks ()
    let ring = ringCreate 64
    if ring = 0 then kernelPanic "msgcap ring allocation"
    let live0 = msgLiveCount ()
    let bad0 = msgInvalidCount ()
    let a = spawnWith "msgcap-send" 0 (heapSize 0L<bytes>) 0L<bytes> ring send
    if int a = 0 then kernelPanic "msgcap sender spawn"
    let args = (ring, procSerialOf (int a), live0, bad0, rt, stale, reuse, range, ringh)
    let b = spawnWith "msgcap-recv" (1 % smpCpusOnline) (heapSize 0L<bytes>) 0L<bytes> args receive
    if int b = 0 then kernelPanic "msgcap receiver spawn"

let extend observers =
    let ready, source = acpiReadyPort ()
    let id = spawnWithEndpointWiring "msgcap-check" 0 (heapSize 0L<bytes>) 0L<bytes> (acpiBindReady ready) run
    if id = 0L<procidentity> then kernelPanic "msgcap check spawn"
    Array.append observers [| source |]
