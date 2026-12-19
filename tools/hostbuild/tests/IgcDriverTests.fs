/// End-to-end test of the same igc driver source used by the OS.
module IgcDriverTests
open HostLayer
open Check

let private runUntil predicate =
    let mutable ticks = 0
    HostBoot.runProcs ()
    while not (predicate ()) && ticks < 2000 do
        VirtualClock.advance 1_000_000L
        HostBoot.runProcs ()
        ticks <- ticks + 1
    predicate ()

let private receive ring =
    let h = ringTryRead ring
    if h >= 0 && bufTake h <> 1 then
        raise (HostFault(sprintf "ring %d delivered buffer %d without a grant" ring h))
    h

let run () =
    group "igc driver: boot, MSI-X, TX handoffs and loopback RX" (fun () ->
        hostIpcReset ()
        hostIpcEnforce ()
        ndInit ()
        ringSetReader ndRegRing
        pciRescan ()
        let opts = { FakeNic.NicOptions.defaults with Mac = Some [| 0x02uy; 0x11uy; 0x22uy; 0x33uy; 0x44uy; 0x55uy |]; AutoReadNs = 10_000L }
        let model, fn = HostDevices.Igc.attach 0 8 0 opts
        model.Loopback <- true
        igcBoot ()
        let mutable reg = -1
        let registered = runUntil (fun () ->
            if reg < 0 then reg <- receive ndRegRing
            reg >= 0)
        check "driver registered" registered (HostSerial.output ())
        if registered then
            let k = ndFrameK reg
            eq "registration kind" ndKindIgc (kRd32 k 0<bytes>)
            eq "registration BDF" 0x40 (kRd32 k 12<bytes>)
            eq "registration MAC" 0x33221102 (kRd32 k 16<bytes>)
            eq "registration queues" 4 (kRd32 k 56<bytes>)
            let tx = int (kRd64 k 24<bytes>)
            let rx = int (kRd64 k 32<bytes>)
            let ctl = int (kRd64 k 40<bytes>)
            let evt = int (kRd64 k 48<bytes>)
            bufRelease reg
            let mutable up = false
            let drainEvents () =
                let mutable h = receive evt
                while h >= 0 do
                    if ndAux h = ndMsgLink && kRd32 (ndFrameK h) 0<bytes> = 1 then up <- true
                    bufRelease h
                    h <- receive evt
                up
            check "link reported up" (runUntil drainEvents) (HostSerial.output ())
            eq "MSI-X enabled" 2 fn.IrqMode
            if up then
                let frame = Array.init 128 (fun i -> byte ((i * 17 + 3) &&& 255))
                Array.blit [| 0x02uy; 0x11uy; 0x22uy; 0x33uy; 0x44uy; 0x55uy |] 0 frame 0 6
                let allocFrame data =
                    let h = ndBufAlloc ()
                    ndSetLen h (Array.length data)
                    bytesCopyIn data (ndFrameK h)
                    h
                let deniedFrame = Array.copy frame
                deniedFrame[6] <- deniedFrame[6] ^^^ 0xFFuy
                let denied = allocFrame deniedFrame
                let h = allocFrame frame
                let before = HostIrq.deliveredVectors().Length
                // Both the wakeup from Recv and the TX pump must reject a handle
                // passed as a bare ring word, then progress to the granted frame.
                eq "ungranted TX queued for wakeup" 1 (ringTryWriteWake tx denied)
                eq "ungranted TX queued for pump" 1 (ringTryWriteWake tx denied)
                eq "TX submitted with a grant" 1 (ringSendBuf tx h)
                eq "TX sender relinquished its reference" 0 (bufTake h)
                let mutable received = -1
                let completed = runUntil (fun () ->
                    if received < 0 then received <- receive rx
                    model.Sent.Count > 0 && received >= 0)
                check "TX and RX completed" completed (HostSerial.output ())
                eq "only granted TX reached the wire" 1 model.Sent.Count
                if model.Sent.Count > 0 then eq "transmitted exact frame" frame model.Sent[0]
                eq "sender still holds the ungranted frame" 1 (bufTake denied)
                bufRelease denied
                if received >= 0 then
                    eq "loopback length" frame.Length (ndLen received)
                    eq "loopback exact frame" frame (bytesCopyOut (ndFrameK received) (ndLen received * 1<bytes>))
                    bufRelease received
                check "hardware interrupt delivered for traffic" (HostIrq.deliveredVectors().Length > before) "no new vector"
                eq "statistics request" 1 (ringTryWriteWake ctl (ndCtlStats <<< 24))
                let mutable stats = -1
                let gotStats = runUntil (fun () ->
                    let mutable item = receive evt
                    while item >= 0 do
                        if ndAux item = ndMsgStats then stats <- item else bufRelease item
                        item <- receive evt
                    stats >= 0)
                check "statistics delivered" gotStats "no stats event"
                if gotStats then
                    let sk = ndFrameK stats
                    check "driver serviced interrupts" (kRd32 sk 16<bytes> > 0) "driver IRQ count is zero"
                    eq "no lost interrupts" 0 (kRd32 sk 20<bytes>)
                    bufRelease stats
            check "model lint clean" model.Device.Passed (sprintf "lint %d, %A" model.Device.LintCount model.Log))
