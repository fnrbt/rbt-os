module UacTest

open Uac

// The dock model independently checks the mixed output. Check capture,
// negotiated format, stop/drain ownership, and jack changes through IPC.
let private wait r (d: int64<ms>) = syncUntil (endpointRecvEvent r) (deadlineInMs d)

let private recvBuf r =
    bufH (pcmTakeBuf r (wait r 2000L<ms>))

let private status (q: AudioClient) (s: int) =
    if endpointTrySend q.Control (uacStatusCmd ||| s) = 1 then recvBuf q.Status else 0<bufh>

let private stat q (s: int) (field: int) =
    let h = status q s
    if h = 0<bufh> then -1
    else
        let value = uacStatusField h field
        bufRelease (bufRaw h)
        value

let private jack (q: AudioClient) (expected: int) =
    let deadline = deadlineInMs 2000L<ms>
    let mutable ok = false
    let mutable more = true
    while not ok && more do
        let event = syncUntil (endpointRecvEvent q.Events) deadline
        if event <= 0 then more <- false
        elif event = (uacJackEvent ||| expected) then ok <- true
    ok

let private jacks q =
    putS "@@headset-ctl jack none\n"
    let unplugged = jack q 0
    putS "@@headset-ctl jack headset\n"
    unplugged && jack q 3

// Two packed frames exercise both signs, in-place overlap, nonzero
// discarded bits, and a mono packet whose start is not word-aligned.
let private packedSamples (p: KPtr) =
    kWr32 p 0<bytes> 0x7FFF8000
    kWr32 p 4<bytes> 0xFFFF0001
    kWr8 p 12<bytes> 0x5A
    uacExpand24 p 2
    let packed = kRd32 p 0<bytes> = 0x00800000 && kRd32 p 4<bytes> = 0x01007FFF
                 && kRd32 p 8<bytes> = 0xFFFF0000 && kRd8 p 12<bytes> = 0x5A
    kWr8 p 3<bytes> 0xFF
    kWr8 p 6<bytes> 0x80
    let dst = kAdd p 16<bytes>
    uacCaptureFrames dst p 2 3<bytes> 2
    let stereo = kRd32 dst 0<bytes> = 0x7FFF8000 && kRd32 dst 4<bytes> = 0xFFFF0001
    uacCaptureFrames dst (kAdd p 3<bytes>) 1 3<bytes> 2
    packed && stereo && kRd32 dst 0<bytes> = 0x7FFF7FFF && kRd32 dst 4<bytes> = 0x00010001

let private testProc (q: AudioClient, gate) =
    bufCapStrict ()
    let mutable st = status q 0
    let deadline = deadlineInMs 10000L<ms>
    let events = endpointRecvEvent q.Events
    let mutable waiting = true
    while waiting && st <> 0<bufh> && (uacStatusField st uacOutField = 0 || uacStatusField st uacInField = 0) do
        let e = syncUntil events deadline
        if e < 0 then waiting <- false
        elif e = uacReadyEvent then
            bufRelease (bufRaw st)
            st <- status q 0
    let ready = st <> 0<bufh> && uacStatusField st uacOutField = 1 && uacStatusField st uacInField = 1
                && uacStatusField st uacHeadphoneField = 1 && uacStatusField st uacMicField = 1
                && uacStatusField st uacRateField = 48000
                && uacStatusField st uacBitsField = 16
    if st <> 0<bufh> then bufRelease (bufRaw st)
    let scratch = bufAlloc 24
    let packed = scratch <> 0 && packedSamples (bufAddrK (bufH scratch))
    if scratch <> 0 then bufRelease scratch
    let run gate rateCode =
        let duplex = atDuplex gate rateCode q "[UAC] duplex" 94 47 true
        let frames = stat q 0 uacFramesField
        let underruns = stat q 0 uacUnderrunsField
        let overruns = stat q 1 uacOverrunsField
        putS "[UAC] playback frames="
        putd frames
        putS " underrun frames="
        putd underruns
        putS " capture overrun frames="
        putd overruns
        nl ()
        duplex && frames = 94 * atFramesPerBuf && underruns = 0 && overruns = 0
    let pcm = ready && packed && run gate 1
    let cancelled = ready && atCancelQueued q && atBackpressure q
    let restarted = pcm && cancelled && run audioTestGateAbsent 2
    let switched = restarted && jacks q
    let errors = stat q 0 uacErrorsField
    putS (if switched && errors = 0 then "[UAC] TEST PASS" else "[UAC] TEST FAIL")
    putS (if ready then " ready=1" else " ready=0")
    putS (if pcm then " duplex=1" else " duplex=0")
    putS (if cancelled then " teardown=1" else " teardown=0")
    putS (if restarted then " restart=1" else " restart=0")
    putS (if switched then " jacks=1" else " jacks=0")
    putS " errors="
    putd errors
    nl ()

let uacTestStart audio gate =
    let p = spawnWithEndpointWiring "usb-audio-test" 0 (heapSize 0L<bytes>) 0L<bytes> (audioTestClientRoot audio gate) testProc
    if procIdentityPid p = 0<pid> then putS "[UAC] TEST FAIL spawning test process\n"
