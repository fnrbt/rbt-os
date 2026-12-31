[<AutoOpen>]
module Tg3Os

// ============================================================================
// RBT-OS zero-copy NetBuf netdev driver proc for Broadcom BCM57766 (14e4:1686)
// / BCM57762 / BCM57765 Gigabit Ethernet (Apple iMac17,1 & Thunderbolt family).
//
// Wraps the pure-F# hardware driver core (drivers/network/tg3.fs) with
// RBT-OS BAR0 64 KiB MMIO, contiguous descriptor DMA pages, MSI/INTx IRQ,
// and zero-copy NetBuf TX/RX directly on netdev rings.
// ============================================================================

let private tg3Tag () = putS "[TG3] "

let private tg3RingLen = 64
let private tg3DescPages = 4 // Status block (64B) + TX ring (1 KiB) + RX Std (2 KiB) + RX Ret (2 KiB)
let private tg3RxBufMax = 2048
let private tg3Caps = ndCapTxIpCsum ||| ndCapTxL4Csum ||| ndCapRxCsum

type private Tg3OsState = {
    Core: Tg3.Tg3State
    Bdf: Bdf
    Bar0: MmioBase
    DescK: KPtr
    DescBusBase: uint64
    DescBytes: int
    TxRing: int
    RxRing: int
    CtlRing: int
    EvtRing: int
    TxBufs: int[]
    RxBufs: int[]
    Irq: IrqWait
    mutable Route: int
    mutable LinkUp: int
    mutable SpeedMbps: int
    mutable RxFrames: int
    mutable TxFrames: int
    mutable RxDrops: int
    mutable TxDrops: int
    mutable Irqs: int
}

let private makeTg3Bus (bar0: MmioBase) : Tg3.Tg3Bus = {
    Read32 = fun off -> uint32 (regRd32 bar0 (int off * 1<regoff>))
    Write32 = fun off v -> regWr32 bar0 (int off * 1<regoff>) (int v)
}

let private makeTg3Pci (b: Bdf) : Tg3.Tg3PciOps = {
    Read16 = fun off -> uint16 (pciRd16 b (off * 1<regoff>))
    Write16 = fun off v -> pciWr16 b (off * 1<regoff>) (int v)
    Read32 = fun off -> uint32 (pciRd32 b (off * 1<regoff>))
    Write32 = fun off v -> pciWr32 b (off * 1<regoff>) (int v)
}

let private makeTg3Dma (baseK: KPtr) (baseBus: uint64) (totalBytes: int) : Tg3.Tg3DmaOps =
    let inBounds (busOff: uint64) (len: int) =
        len >= 0 && busOff >= baseBus && (busOff - baseBus) + uint64 len <= uint64 totalBytes
    {
        ReadMem = fun busOff dst dstOff len ->
            if len = 0 then true
            elif dstOff < 0 || dstOff + len > dst.Length || not (inBounds busOff len) then false
            else
                let src = kAdd baseK (int (busOff - baseBus) * 1<bytes>)
                for i in 0 .. len - 1 do
                    dst.[dstOff + i] <- byte (kRd8 src (i * 1<bytes>))
                true
        WriteMem = fun busOff src srcOff len ->
            if len = 0 then true
            elif srcOff < 0 || srcOff + len > src.Length || not (inBounds busOff len) then false
            else
                let dst = kAdd baseK (int (busOff - baseBus) * 1<bytes>)
                for i in 0 .. len - 1 do
                    kWr8 dst (i * 1<bytes>) (int src.[srcOff + i])
                true
        Wmb = fun () -> dmaWmb ()
        Rmb = fun () -> dmaRmb ()
    }

let private tg3NetBufBus (h: int) : uint64 =
    uint64 (dmaRaw (dmaOfKva (ndFrameK h)))

let private tg3FillRxRing (os: Tg3OsState) : bool =
    let mutable ok = true
    let mutable posted = 0
    while ok && posted < tg3RingLen - 1 do
        let h = ndBufAlloc ()
        if h <= 0 then
            ok <- false
        else
            os.RxBufs.[posted] <- h
            if Tg3.postRxBufferNoKickFast os.Core (tg3NetBufBus h) tg3RxBufMax posted >= 0 then
                posted <- posted + 1
            else
                bufRelease h
                os.RxBufs.[posted] <- 0
                ok <- false
    if posted > 0 then Tg3.commitRxProducer os.Core
    ok

let private tg3UpdateLink (os: Tg3OsState) =
    match Tg3.pollLink os.Core with
    | Tg3.Tg3Ok ls ->
        let up = if ls.Up then 1 else 0
        if up <> os.LinkUp || ls.SpeedMbps <> os.SpeedMbps then
            os.LinkUp <- up
            os.SpeedMbps <- ls.SpeedMbps
            ndDrvLink os.EvtRing up ls.SpeedMbps |> ignore
    | Tg3.Tg3Err _ -> ()

let private tg3Service (os: Tg3OsState) =
    if Tg3.readStatusBlockFast os.Core then
        let sb = os.Core.LastStatus
        if (sb.Status &&& Tg3.SD_STATUS_LINK_CHG) <> 0u then
            tg3UpdateLink os

        // Reclaim completed zero-copy TX NetBufs
        let _ = Tg3.reapTxCompletions os.Core sb.TxConsumer (fun slot ->
            let h = os.TxBufs.[slot]
            if h > 0 then
                bufRelease h
                os.TxBufs.[slot] <- 0
                os.TxFrames <- os.TxFrames + 1)

        // Deliver zero-copy RX NetBufs directly to netdev and repost fresh buffers
        let mutable budget = tg3RingLen
        let mutable postedAny = false
        let mutable reapedAny = false
        while budget > 0 do
            let rc = Tg3.reapRxZeroCopyFast os.Core sb.RxRetProducer
            if rc = 1 then
                reapedAny <- true
                budget <- budget - 1
                let meta = os.Core.LastRxMeta
                let slot = meta.OpaqueIdx
                if slot >= 0 && slot < tg3RingLen && os.RxBufs.[slot] > 0 then
                    let frame = os.RxBufs.[slot]
                    let valid = not meta.HasError && meta.FrameLen >= 14 && meta.FrameLen <= 1518
                    let replacement = if valid then ndBufAlloc () else 0
                    if replacement > 0 then
                        os.RxBufs.[slot] <- replacement
                        ndSetLen frame meta.FrameLen
                        if ndDrvDeliver os.RxRing frame = 1 then os.RxFrames <- os.RxFrames + 1
                        else os.RxDrops <- os.RxDrops + 1
                        if Tg3.postRxBufferNoKickFast os.Core (tg3NetBufBus replacement) tg3RxBufMax slot >= 0 then
                            postedAny <- true
                    else
                        os.RxDrops <- os.RxDrops + 1
                        if Tg3.postRxBufferNoKickFast os.Core (tg3NetBufBus frame) tg3RxBufMax slot >= 0 then
                            postedAny <- true
            else
                budget <- 0
        if reapedAny then Tg3.commitRxReturnConsumer os.Core
        if postedAny then Tg3.commitRxProducer os.Core
        Tg3.ackInterrupt os.Core sb.Tag

    // Submit pending zero-copy TX NetBufs
    let mutable txBudget = tg3RingLen
    while txBudget > 0 && Tg3.txRingFree os.Core > 0 do
        txBudget <- txBudget - 1
        let frame = ringTryRead os.TxRing
        if frame <= 0 then txBudget <- 0
        elif bufTake frame = 1 then
            let len = ndLen frame
            if os.LinkUp = 0 || len < 14 || len > 1518 then
                os.TxDrops <- os.TxDrops + 1
                bufRelease frame
            else
                let slot = Tg3.submitTxZeroCopyFast os.Core (tg3NetBufBus frame) len Tg3.TXD_FLAG_COAL_NOW 0us
                if slot >= 0 then
                    os.TxBufs.[slot] <- frame
                else
                    os.TxDrops <- os.TxDrops + 1
                    bufRelease frame

let private tg3PutMac (m: byte[]) =
    for i in 0 .. 5 do
        putx8 (int m.[i])
        if i < 5 then putc 58

let private tg3Proc (port, acpi, b: Bdf) =
    bufCapStrict ()
    let bar0 = barMap (pciBarOf b 0)
    let descK = pageAllocContiguousK tg3DescPages
    let txR = ringCreate 256
    let rxR = ringCreate 256
    let ctlR = ringCreate 16
    let evtR = ringCreate 16
    let irq = irqWaitAlloc ()
    if kIsNull descK || txR = 0 || rxR = 0 || ctlR = 0 || evtR = 0 then
        tg3Tag (); putS "allocation failed\n"
        if not (kIsNull descK) then pageFreeContiguousK descK (tg3DescPages * 1<pages>)
        ndDrvFreeRings txR rxR ctlR evtR
        irqWaitFree irq true |> ignore
        acpiCloseClient acpi
        ndClosePort port
    else
        let descBytes = tg3DescPages * 4096
        kZero descK (descBytes * 1<bytes>)
        let descBus = uint64 (dmaRaw (dmaOfKva descK))
        let core = Tg3.createState (makeTg3Bus bar0) (makeTg3Dma descK descBus descBytes) (makeTg3Pci b)
        let os = {
            Core = core
            Bdf = b
            Bar0 = bar0
            DescK = descK
            DescBusBase = descBus
            DescBytes = descBytes
            TxRing = txR
            RxRing = rxR
            CtlRing = ctlR
            EvtRing = evtR
            TxBufs = Array.zeroCreate tg3RingLen
            RxBufs = Array.zeroCreate tg3RingLen
            Irq = irq
            Route = -1
            LinkUp = 0
            SpeedMbps = 0
            RxFrames = 0
            TxFrames = 0
            RxDrops = 0
            TxDrops = 0
            Irqs = 0
        }
        let mutable irqOk = msiProgram b (irqWaitVector irq) bspLapicId
        if not irqOk then
            let route = pciIntxRoute acpi b
            if route >= 0 && ioapicBindIntx route irq then
                os.Route <- route
                irqOk <- true
        acpiCloseClient acpi

        let hwReady =
            irqOk
            && (match Tg3.probePci core with Tg3.Tg3Ok _ -> true | _ -> false)
            && (match Tg3.resetChip core with Tg3.Tg3Ok _ -> true | _ -> false)
            && (match Tg3.readMacAddress core with Tg3.Tg3Ok _ -> true | _ -> false)
            && (match Tg3.phyInitGigabit core with Tg3.Tg3Ok _ -> true | _ -> false)
            && (match Tg3.initStatusBlock core descBus with Tg3.Tg3Ok _ -> true | _ -> false)
            && (match Tg3.initTxRing core (descBus + 0x0400UL) 0UL 0 tg3RingLen with Tg3.Tg3Ok _ -> true | _ -> false)
            && (match Tg3.initRxStdRing core (descBus + 0x1000UL) 0UL 0 tg3RingLen with Tg3.Tg3Ok _ -> true | _ -> false)
            && (match Tg3.initRxRetRing core (descBus + 0x2000UL) tg3RingLen with Tg3.Tg3Ok _ -> true | _ -> false)
            && (match Tg3.startHardware core 10u 10u 1u 1u with Tg3.Tg3Ok _ -> true | _ -> false)
            && tg3FillRxRing os

        let macLo = int (Tg3.rdU32 core.Mac 0)
        let macHi = int (Tg3.rdU16 core.Mac 4)
        if hwReady && ndDrvRegister port ndKindTg3 tg3Caps 1500 (int b) macLo macHi txR rxR ctlR evtR = 1 then
            tg3Tag (); putS "BCM57766 ready "; tg3PutMac core.Mac; nl ()
            tg3UpdateLink os
            let waitEvt = Choose(Wrap(WaitIrq irq, fun _ -> 2), Choose(RingReadable ctlR, RingReadable txR))
            while true do
                tg3Service os
                let c = ringTryRead ctlR
                if c > 0 then
                    ndDrvStats evtR os.RxFrames os.TxFrames os.RxDrops os.TxDrops os.Irqs 0 |> ignore
                let wake = syncUntil waitEvt (deadlineInMs 1000L<ms>)
                if wake = 2 then
                    os.Irqs <- os.Irqs + 1
                    if os.Route >= 0 then ioapicRearmIntx os.Route irq
                else
                    tg3UpdateLink os
        else
            tg3Tag (); putS "init or registration failed\n"
            if os.Route >= 0 then ioapicUnbindIntx os.Route irq
            irqWaitFree irq true |> ignore
            for i in 0 .. tg3RingLen - 1 do
                if os.RxBufs.[i] > 0 then bufRelease os.RxBufs.[i]
                if os.TxBufs.[i] > 0 then bufRelease os.TxBufs.[i]
            pageFreeContiguousK descK (tg3DescPages * 1<pages>)
            ndDrvFreeRings txR rxR ctlR evtR
            ndClosePort port

let private tg3FindAdapter () : Bdf option =
    let n = pciCount ()
    let mutable i = 0
    let mutable found : Bdf option = None
    while i < n && found.IsNone do
        if pciVendorOf i = int Tg3.PCI_VENDOR_ID_BROADCOM
           && Tg3.isSupportedDevice (uint16 (pciDeviceOf i))
           && pciHdrOf i = 0 then
            let b = pciEntBdf i
            let bar = pciBarOf b 0
            if barIsMem bar && barBytes bar >= int64 Tg3.BAR0_SIZE * 1L<bytes> then
                found <- Some b
        i <- i + 1
    found

let tg3Boot port acpi =
    let entry = tg3FindAdapter ()
    let p = ndSpawnRouted "tg3" port acpi entry tg3Proc
    if entry.IsSome && p = 0<pid> then kernelPanic "tg3 wiring"
