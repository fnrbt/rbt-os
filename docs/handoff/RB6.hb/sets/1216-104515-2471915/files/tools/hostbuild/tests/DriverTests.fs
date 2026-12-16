/// A small driver written only against the layer (hw/time/mem/addr), the way OS drivers will be, run on the
/// host machine against PciTests.InvertDevice: enumerate, map, enable, MSI-X, DMA buffer, doorbell, wait.
module DriverTests
open HostLayer
open Check

[<Struct; RawOverlay>]
type InvertRegs = { mutable Addr: DmaAddr; mutable Len: int64; mutable Doorbell: int64; Status: int64; DmaFailures: int64 }

/// The "driver": no Raw, no integers added to bases, no TSC.
let private invertOnce (buf: DmaBuf) (len: int) (onIrq: int<vector> -> (unit -> unit) -> unit) : int<waitres> * int =
    let ent = pciFindId 0x1AF4 0x10FF 0
    let b = pciEntBdf ent
    let regsBase = barMap (pciBarOf b 0)
    let mutable regs = regStruct<InvertRegs> regsBase
    pciEnable b true false true
    let v = vectorAlloc ()
    let irqs = ref 0
    onIrq v (fun () -> irqs.Value <- irqs.Value + 1; lapicEoi ())
    if msixOn b then
        msixSetVector b 0 v 0
    regs.Addr <- dmaBufAt buf 0L<bytes>
    regs.Len <- int64 len
    dmaWmb ()
    regs.Doorbell <- 1L
    let r = regWait32 regsBase 24<regoff> 1 1 (deadlineInUs 100L<us>)
    r, irqs.Value

let run () =
    group "a layer-only driver on the host machine (PCI, MSI-X, DMA, deadlines)" (fun () ->
        let dev = PciTests.InvertDevice()
        HostPci.attach 0 5 0 2 dev |> ignore
        pciRescan ()
        timeSetTscPerUs 1000L
        let buf = dmaPages 1<pages>
        let k = dmaBufK buf
        let t0 = nowUs ()
        let res, irqs =
            // the stubs fake (step 4) will install handlers; here the test does it
            kWr32 k 0<bytes> 0x00FF00FF
            invertOnce buf 4 (fun v h -> HostIrq.setHandler (int v) h)
        check "status matched before the deadline" (waitMatched res) ""
        eq "buffer inverted by device DMA" 0xFF00FF00 (kRd32 k 0<bytes>)
        eq "one MSI-X interrupt, EOI'd" (1, 1) (irqs, HostIrq.eoiCount ())
        check "virtual time advanced by the device latency (5 us)" (nowUs () - t0 >= 5L<us>) ""
        eq "the device is found by class too" (pciFindId 0x1AF4 0x10FF 0) (pciFindClass 0x01 0x80 -1 0)
        eq "no second device" -1 (pciFindId 0x1AF4 0x10FF 1)
        eq "ring slot 3 of 16-byte entries" (dmaBufAt buf 48L<bytes>) (ringSlotDma buf 16<bytes> 3)
        ringPublish32 buf 16<bytes> 2 12<bytes> 0x8001
        eq "ringPublish32 writes the ownership word" 0x8001 (kRd32 (ringSlotK buf 16<bytes> 2) 12<bytes>)
        dmaWrAddrAt buf 10 (dmaBufAt buf 64L<bytes>)
        eq "dmaWrAddrAt: 64-bit device address at index 10" (int64 (dmaBufAt buf 64L<bytes>)) (kRd64 k 80<bytes>)
        faults "an offset past the DmaBuf faults" (fun () -> dmaBufKAt buf 4096L<bytes>)
        check "dmaPagesTry 0 pages: invalid" (not (dmaBufValid (dmaPagesTry 0<pages>))) ""
        eq "DmaBuf size" 4096L<bytes> (dmaBufBytes buf))

    group "deadlines: a device that never answers times out in virtual time" (fun () ->
        HostPci.attach 0 6 0 0 (PciTests.InvertDevice()) |> ignore
        pciRescan ()
        timeSetTscPerUs 1000L
        let b = pciEntBdf (pciFindId 0x1AF4 0x10FF 0)
        let regs = barMap (pciBarOf b 0)
        let t0 = nowUs ()
        check "no doorbell: times out" (waitTimedOut (regWait32 regs 24<regoff> 1 1 (deadlineInMs 500L<ms>))) ""
        check "after 500 ms of virtual time" (nowUs () - t0 >= 500_000L<us>) ""
        spinUs 30L<us>
        check "spinUs advances the clock" (nowUs () - t0 >= 500_030L<us>) "")
