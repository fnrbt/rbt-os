/// Generated overlay classes: rbt RawOverlay layout, field widths, bitfield read-modify-write, units.
module OverlayTests
open HostLayer
open Check
open OverlaySample

let private page () = kvaOfPaddr (HostMem.allocPhys 4096L * 1L<paddr>)

let run () =
    group "overlay layout = rbt RawOverlay (sizes, offsets)" (fun () ->
        eq "VirtioCommonCfg size" 56<bytes> overlaySize<VirtioCommonCfg>
        eq "Desc size" 32<bytes> overlaySize<Desc>
        eq "nested-module overlay size" 3<bytes> overlaySize<Inner.Small>
        let k = page ()
        let mutable cfg = overlay<VirtioCommonCfg> k
        cfg.queueDeviceHi <- 7
        cfg.deviceStatus <- 15uy
        cfg.numQueues <- 3s
        eq "queueDeviceHi at 52" 7 (kRd32 k 52<bytes>)
        eq "deviceStatus at 20 (1 byte)" 15 (kRd8 k 20<bytes>)
        eq "configGeneration untouched" 0 (kRd8 k 21<bytes>)
        eq "numQueues at 18 (2 bytes)" 3 (kRd16 k 18<bytes>)
        kWr16 k 24<bytes> 0x100
        eq "queueSize reads memory" 256s cfg.queueSize)

    group "bitfields, units, read-only fields, arrays of overlays" (fun () ->
        let k = page ()
        let mutable d = overlay<Desc> k
        d.Kind <- 0xF
        d.Valid <- true
        d.Rest <- 0x0ABCDEF
        d.Tail <- 0xEEuy
        eq "Kind+Valid share the container at 12" 0x1F (kRd32 k 12<bytes>)
        eq "Rest starts a new container at 16" 0x0ABCDEF (kRd32 k 16<bytes>)
        eq "Tail after the container" 0xEE (kRd8 k 20<bytes>)
        d.Kind <- 2
        eq "writing Kind keeps Valid" 0x12 (kRd32 k 12<bytes>)
        d.Kind <- 0x12
        eq "a too-wide value is masked to the field" 0x12 (kRd32 k 12<bytes>)
        check "Valid reads as bool" d.Valid ""
        d.Addr <- dmaOfKva k
        d.Len <- 512<bytes>
        eq "measured DMA field" (dmaOfKva k) d.Addr
        eq "measured length" 512<bytes> d.Len
        kWrPtr k 24<bytes> k
        eq "read-only KPtr field" k d.Owner
        let other = overlay<Desc> k
        eq "two views of one address see the same memory" 512<bytes> other.Len
        let mutable second = overlayAt<Desc> k 1
        second.Len <- 9<bytes>
        eq "overlayAt index 1 is 32 bytes on" 9 (kRd32 k 40<bytes>)
        faults "an overlay on unmapped memory faults on access" (fun () -> (overlay<Desc> kptrNull).Len))
