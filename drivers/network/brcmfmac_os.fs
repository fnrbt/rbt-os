[<AutoOpen>]
module BrcmfmacOs

// ============================================================================
// RBT-OS Full-MAC Wi-Fi driver proc for Broadcom BCM43602 (14e4:43ba).
//
// Wraps the pure-F# hardware driver core (drivers/network/brcmfmac.fs) with
// RBT-OS BAR0 (chip/Axi/PCIe2) + BAR2 (TCM RAM) MMIO, contiguous MsgBuf ring
// DMA pages, fwclient policy "brcm/brcmfmac43602-pcie.bin", and zero-copy
// NetBuf data TX/RX directly on netdev (ndKindWifi).
// ============================================================================

let private brcmTag () = putS "[BRCMFMAC] "

let private brcmDmaPages = 16 // Common rings + flowring + IOCTL req/resp DMA pages
let private brcmRingDepth = 64
let private brcmRxBufMax = 2048

type private BrcmfmacOsState = {
    Ports: WfDriverPorts
    Notices: WfNotices
    Core: Brcmfmac.BrcmfmacState
    Bar0: MmioBase
    Bar2: MmioBase
    RingK: KPtr
    RingBusBase: uint64
    RingBytes: int
    TxBufs: int[]
    TxPktIds: uint32[]
    RxBufs: int[]
    TxHdrScratch: byte[]
    mutable StationAttached: bool
    mutable FlowActive: bool
    mutable PortUp: int
    mutable MacLo: int
    mutable MacHi: int
    mutable NdTx: int
    mutable NdRx: int
    mutable NdCtl: int
    mutable NdEvt: int
    mutable PendH: int
    mutable RxFrames: int
    mutable TxFrames: int
    mutable RxDrops: int
    mutable TxDrops: int
    mutable NextPktId: uint32
}

let private makeBrcmBus (bar0: MmioBase) (bar2: MmioBase) : Brcmfmac.BrcmfmacBus = {
    Bar0Read32 = fun off -> uint32 (regRd32 bar0 (int off * 1<regoff>))
    Bar0Write32 = fun off v -> regWr32 bar0 (int off * 1<regoff>) (int v)
    Bar2Read32 = fun off -> uint32 (regRd32 bar2 (int off * 1<regoff>))
    Bar2Write32 = fun off v -> regWr32 bar2 (int off * 1<regoff>) (int v)
    Bar2Read16 = fun off -> uint16 (regRd16 bar2 (int off * 1<regoff>))
    Bar2Write16 = fun off v -> regWr16 bar2 (int off * 1<regoff>) (int v)
    Bar2WriteBytes = fun off src srcOff len ->
        for i in 0 .. len - 1 do
            regWr8 bar2 ((int off + i) * 1<regoff>) (int src.[srcOff + i])
}

let private makeBrcmPci (b: Bdf) : Brcmfmac.BrcmfmacPciOps = {
    Read16 = fun off -> uint16 (pciRd16 b (off * 1<regoff>))
    Write16 = fun off v -> pciWr16 b (off * 1<regoff>) (int v)
    Read32 = fun off -> uint32 (pciRd32 b (off * 1<regoff>))
    Write32 = fun off v -> pciWr32 b (off * 1<regoff>) (int v)
}

let private makeBrcmDma (baseK: KPtr) (baseBus: uint64) (totalBytes: int) : Brcmfmac.BrcmfmacDmaOps =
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

let private brcmNetBufBus (h: int) : uint64 =
    uint64 (dmaRaw (dmaOfKva (ndFrameK h)))

let private brcmPostInitialRx (os: BrcmfmacOsState) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < brcmRingDepth - 1 do
        let h = ndBufAlloc ()
        if h <= 0 then ok <- false
        else
            os.RxBufs.[i] <- h
            if Brcmfmac.postRxZeroCopyFast os.Core (uint32 i) (brcmNetBufBus h) brcmRxBufMax = 1 then
                i <- i + 1
            else
                bufRelease h
                os.RxBufs.[i] <- 0
                ok <- false
    ok

let private brcmBoot (os: BrcmfmacOsState) : bool =
    match Brcmfmac.probePci os.Core with
    | Brcmfmac.BrcmfErr _ -> brcmTag (); putS "PCI probe failed\n"; false
    | Brcmfmac.BrcmfOk _ ->
        match Brcmfmac.recognizeChip os.Core with
        | Brcmfmac.BrcmfErr _ -> brcmTag (); putS "unsupported chip\n"; false
        | Brcmfmac.BrcmfOk (cid, rev) ->
            brcmTag (); putS "chip BCM"; putd (int cid); putS " rev "; putd (int rev); nl ()
            let fwCli = fwClientOpen os.Ports.Firmware
            let fwh = fwLoad fwCli Brcmfmac.FW_POLICY_BCM43602 120000000
            if fwh <= 0 then
                brcmTag (); putS "firmware load failed err="; putd fwh; nl ()
                false
            else
                let fwLen = bufLen fwh
                let fwSrc = bufAddrPtr fwh
                let fwBytes = Array.zeroCreate<byte> fwLen
                for i in 0 .. fwLen - 1 do
                    fwBytes.[i] <- byte (kRd8 fwSrc (i * 1<bytes>))
                bufRelease fwh
                let nvram = Array.zeroCreate<byte> 0
                match Brcmfmac.uploadFirmwareAndNvram os.Core fwBytes nvram with
                | Brcmfmac.BrcmfErr _ -> brcmTag (); putS "TCM firmware upload failed\n"; false
                | Brcmfmac.BrcmfOk _ ->
                    match Brcmfmac.handshakeSharedInfo os.Core with
                    | Brcmfmac.BrcmfErr _ -> brcmTag (); putS "shared_info handshake failed\n"; false
                    | Brcmfmac.BrcmfOk si ->
                        brcmTag (); putS "shared v"; putd (int si.Version); putS " fwid=0x"; putx32 (int si.FwId); nl ()
                        let b = os.RingBusBase
                        let ringsOk =
                            (match Brcmfmac.initCommonRing os.Core Brcmfmac.RING_H2D_CTRL_SUBMIT (b + 0x0000UL) 32 with Brcmfmac.BrcmfOk () -> true | _ -> false)
                            && (match Brcmfmac.initCommonRing os.Core Brcmfmac.RING_H2D_RXPOST (b + 0x1000UL) brcmRingDepth with Brcmfmac.BrcmfOk () -> true | _ -> false)
                            && (match Brcmfmac.initCommonRing os.Core Brcmfmac.RING_D2H_CTRL_COMPLETE (b + 0x2000UL) 32 with Brcmfmac.BrcmfOk () -> true | _ -> false)
                            && (match Brcmfmac.initCommonRing os.Core Brcmfmac.RING_D2H_TX_COMPLETE (b + 0x3000UL) brcmRingDepth with Brcmfmac.BrcmfOk () -> true | _ -> false)
                            && (match Brcmfmac.initCommonRing os.Core Brcmfmac.RING_D2H_RX_COMPLETE (b + 0x4000UL) brcmRingDepth with Brcmfmac.BrcmfOk () -> true | _ -> false)
                        if not ringsOk then
                            brcmTag (); putS "common ring init failed\n"; false
                        else
                            Brcmfmac.initIoctlBuffers os.Core (b + 0x6000UL) (b + 0x7000UL) 1024
                            Brcmfmac.enableHostReadyAndIrqs os.Core
                            match Brcmfmac.getMacAddress os.Core with
                            | Brcmfmac.BrcmfOk mac ->
                                os.MacLo <- int (Brcmfmac.rdU32 mac 0)
                                os.MacHi <- int (Brcmfmac.rdU16 mac 4)
                            | Brcmfmac.BrcmfErr _ ->
                                os.Core.Mac.[0] <- 0x02uy; os.Core.Mac.[1] <- 0x10uy; os.Core.Mac.[2] <- 0x6Buy
                                os.Core.Mac.[3] <- 0x43uy; os.Core.Mac.[4] <- 0x60uy; os.Core.Mac.[5] <- 0x20uy
                                os.MacLo <- int (Brcmfmac.rdU32 os.Core.Mac 0)
                                os.MacHi <- int (Brcmfmac.rdU16 os.Core.Mac 4)
                            let _ = Brcmfmac.interfaceUp os.Core
                            let bcast = [| 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |]
                            match Brcmfmac.createFlowRing os.Core 0 (b + 0x8000UL) brcmRingDepth bcast with
                            | Brcmfmac.BrcmfOk _ -> os.FlowActive <- true
                            | Brcmfmac.BrcmfErr _ -> os.FlowActive <- false
                            brcmPostInitialRx os

let private brcmService (os: BrcmfmacOsState) =
    let _ = Brcmfmac.readAndAckMailboxIrq os.Core

    // Reclaim completed zero-copy TX NetBufs
    let mutable txBudget = brcmRingDepth
    while txBudget > 0 && Brcmfmac.reapTxCompleteFast os.Core = 1 do
        txBudget <- txBudget - 1
        let reqId = os.Core.LastTxCmplt.RequestId
        let mutable i = 0
        while i < brcmRingDepth do
            if os.TxBufs.[i] > 0 && os.TxPktIds.[i] = reqId then
                bufRelease os.TxBufs.[i]
                os.TxBufs.[i] <- 0
                os.TxPktIds.[i] <- 0u
                os.TxFrames <- os.TxFrames + 1
                i <- brcmRingDepth
            else i <- i + 1

    // Deliver completed zero-copy RX NetBufs directly to netdev & repost replacement
    let mutable rxBudget = brcmRingDepth
    while rxBudget > 0 && Brcmfmac.reapRxZeroCopyFast os.Core = 1 do
        rxBudget <- rxBudget - 1
        let meta = os.Core.LastRxCmplt
        let slot = int meta.RequestId
        if slot >= 0 && slot < brcmRingDepth && os.RxBufs.[slot] > 0 then
            let frame = os.RxBufs.[slot]
            let valid = os.PortUp = 1 && meta.DataLen >= 14 && meta.DataLen <= 1518
            let replacement = if valid then ndBufAlloc () else 0
            if replacement > 0 then
                os.RxBufs.[slot] <- replacement
                ndSetLen frame meta.DataLen
                if ndDrvDeliver os.NdRx frame = 1 then os.RxFrames <- os.RxFrames + 1
                else os.RxDrops <- os.RxDrops + 1
                Brcmfmac.postRxZeroCopyFast os.Core (uint32 slot) (brcmNetBufBus replacement) brcmRxBufMax |> ignore
            else
                os.RxDrops <- os.RxDrops + 1
                Brcmfmac.postRxZeroCopyFast os.Core (uint32 slot) (brcmNetBufBus frame) brcmRxBufMax |> ignore

let private brcmOnNdTx (os: BrcmfmacOsState) (h: int) =
    let len = ndLen h
    if not os.FlowActive || os.PortUp = 0 || len < 14 || len > 1518 then
        os.TxDrops <- os.TxDrops + 1
        bufRelease h
    else
        let mutable freeSlot = -1
        let mutable i = 0
        while i < brcmRingDepth && freeSlot < 0 do
            if os.TxBufs.[i] = 0 then freeSlot <- i
            i <- i + 1
        if freeSlot < 0 then
            os.TxDrops <- os.TxDrops + 1
            bufRelease h
        else
            let srcK = ndFrameK h
            for j in 0 .. 13 do os.TxHdrScratch.[j] <- byte (kRd8 srcK (j * 1<bytes>))
            let pktId = os.NextPktId
            os.NextPktId <- if pktId >= 0x7FFFFFFFu then 1u else pktId + 1u
            if Brcmfmac.submitTxZeroCopyFast os.Core 0 pktId (brcmNetBufBus h) len os.TxHdrScratch 0 = 1 then
                os.TxBufs.[freeSlot] <- h
                os.TxPktIds.[freeSlot] <- pktId
            else
                os.TxDrops <- os.TxDrops + 1
                bufRelease h

let private brcmServe (os: BrcmfmacOsState) =
    os.NdTx <- ringCreate 256
    os.NdRx <- ringCreate 256
    os.NdCtl <- ringCreate 16
    os.NdEvt <- ringCreate 16
    let caps = wfCapBand2 ||| wfCapBand5 ||| wfCapHwCrypto ||| wfCapPs
    if ndDrvRegister os.Ports.Network ndKindWifi 0 1500 os.Ports.Radio.Bdf
                     os.MacLo os.MacHi os.NdTx os.NdRx os.NdCtl os.NdEvt = 1 then
        os.StationAttached <- wfDrvRegister os.Ports.Events wfChipBrcm caps os.MacLo os.MacHi 0 = 1
        brcmTag (); putS "serving Full-MAC Wi-Fi "; putMac os.MacLo os.MacHi; nl ()
        let irq = Wrap(WaitIrq os.Ports.Radio.Irq, fun _ -> 2)
        let makeReq () =
            let netEv = Choose(Wrap(Recv os.NdTx, fun h -> os.PendH <- h; 4),
                               Wrap(Recv os.NdCtl, fun _ -> 0))
            if os.StationAttached then
                Choose(Wrap(endpointRecvEvent os.Ports.Commands, fun h -> os.PendH <- h; 3), netEv)
            else netEv
        let mutable requests = makeReq ()
        let mutable evt = Choose(irq, requests)
        let mutable selected = NOT_READY
        while true do
            brcmService os
            if selected = 2 then wfRearm os.Ports.Radio
            let r = if selected = 2 || selected = NOT_READY then trySync requests else selected
            if r = 3 then
                if os.PendH = ENDPOINT_CLOSED then
                    os.StationAttached <- false
                    requests <- makeReq ()
                    evt <- Choose(irq, requests)
                elif wfTake os.Ports.Commands os.PendH then
                    let h = os.PendH
                    if wfValid h then
                        let k = wfKind h
                        let c = kStruct<WfCookie> (wfBody h)
                        if k = wfkPort then
                            os.PortUp <- if c.arg <> 0 then 1 else 0
                            wfLinkChange os.Notices os.PortUp
                            wfDrvDone os.Ports.Events c.cookie k 0 0
                        elif k = wfkLeave then
                            os.PortUp <- 0
                            wfLinkChange os.Notices 0
                            wfDrvDone os.Ports.Events c.cookie k 0 0
                        else
                            wfDrvDone os.Ports.Events c.cookie k 0 0
                    bufRelease h
            elif r = 4 && os.PendH > 0 && bufTake os.PendH = 1 then
                brcmOnNdTx os os.PendH
            let wait = wfNoticeEvent os.Notices os.NdEvt os.Ports.Events os.StationAttached evt
            selected <- syncUntil wait deadlineNever
    else
        ndDrvFreeRings os.NdTx os.NdRx os.NdCtl os.NdEvt
        brcmTag (); putS "netdev registration rejected\n"

/// Kernel driver proc entry point for Broadcom BCM43602 (14e4:43ba).
let brcmfmacMain (ports: WfDriverPorts) =
    bufCapStrict ()
    if wfBindIrq ports then
        let b = ports.Radio.Bdf * 1<bdf>
        let bar0 = ports.Radio.Bar
        let bar2 = barMap (pciBarOf b 2)
        let ringK = pageAllocContiguousK brcmDmaPages
        if kIsNull ringK then
            brcmTag (); putS "DMA pool allocation failed\n"
            fwClosePort ports.Firmware
            ndClosePort ports.Network
            wfUnbind ports.Radio
        else
            let ringBytes = brcmDmaPages * 4096
            kZero ringK (ringBytes * 1<bytes>)
            let ringBus = uint64 (dmaRaw (dmaOfKva ringK))
            let core = Brcmfmac.createState (makeBrcmBus bar0 bar2) (makeBrcmDma ringK ringBus ringBytes) (makeBrcmPci b)
            let os = {
                Ports = ports
                Notices = wfNotices ()
                Core = core
                Bar0 = bar0
                Bar2 = bar2
                RingK = ringK
                RingBusBase = ringBus
                RingBytes = ringBytes
                TxBufs = Array.zeroCreate brcmRingDepth
                TxPktIds = Array.zeroCreate brcmRingDepth
                RxBufs = Array.zeroCreate brcmRingDepth
                TxHdrScratch = Array.zeroCreate 16
                StationAttached = false
                FlowActive = false
                PortUp = 0
                MacLo = 0
                MacHi = 0
                NdTx = 0
                NdRx = 0
                NdCtl = 0
                NdEvt = 0
                PendH = 0
                RxFrames = 0
                TxFrames = 0
                RxDrops = 0
                TxDrops = 0
                NextPktId = 1u
            }
            if brcmBoot os then
                brcmServe os
            for i in 0 .. brcmRingDepth - 1 do
                if os.RxBufs.[i] > 0 then bufRelease os.RxBufs.[i]
                if os.TxBufs.[i] > 0 then bufRelease os.TxBufs.[i]
            pageFreeContiguousK ringK (brcmDmaPages * 1<pages>)
            wfUnbind ports.Radio
