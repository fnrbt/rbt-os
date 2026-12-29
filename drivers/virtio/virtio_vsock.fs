module VirtioVsock

// ============================================================================
// Modern virtio 1.0 PCI guest driver for QEMU vhost-vsock-pci
// (vendor 0x1AF4, device 0x1053, queues: rx=0, tx=1, event=2,
//  device config [+0]: 8-byte LE guest_cid).
//
// Spec basis: OASIS VirtIO 1.2 sections 4.1.4 (modern PCI) and 5.10 (Socket
// Device), and Linux v7.0 net/vmw_vsock/virtio_transport.c +
// include/uapi/linux/virtio_vsock.h.
//
// Reuses HvVsock's 44-byte virtio_vsock_hdr layout and overflow-free mod-2^32
// credit arithmetic for a single client stream (guestCid, localPort) ->
// (VSOCK_CID_HOST, hostPort).
//
// Heap rule: zero process-heap pointers in module mutables (only scalars,
// KPtr raw pages, and MmioBase values).
// ============================================================================

let VIRTIO_VSOCK_VENDOR = 0x1AF4
let VIRTIO_VSOCK_DEVICE = 0x1053

let Q_RX = 0
let Q_TX = 1
let Q_EVENT = 2

// Dedicated slots in Virtio's generalized virtqueue table (0..63).
// Existing owners: vnet (1,2), scsi (3), gpu_virtio (4).
let VQ_RX_SLOT = 5
let VQ_TX_SLOT = 6
let VQ_EVENT_SLOT = 7

let VIRTIO_VSOCK_EVENT_TRANSPORT_RESET = 0u

let GUEST_RX_BUF_BYTES = 65536

// ============================================================================
// Pure guest single-stream state machine (HOST_TEST + RBT kernel)
// ============================================================================

type GuestStreamState =
    | Idle
    | Connecting
    | Connected
    | Closed

type GuestStream =
    { GuestCid: uint64
      LocalPort: uint32
      HostPort: uint32
      mutable State: GuestStreamState
      BufAlloc: uint32
      mutable RxCnt: uint32
      mutable FwdCnt: uint32
      mutable LastFwdCntSent: uint32
      mutable TxCnt: uint32
      mutable PeerBufAlloc: uint32
      mutable PeerFwdCnt: uint32
      mutable CreditUpdatePending: bool
      mutable NeedCreditRequest: bool
      mutable ResetSeen: bool
      RxBuf: byte[]
      mutable RxHead: int
      mutable RxTail: int
      mutable RxCount: int }

let guestIsValidCid (cid: uint64) : bool =
    cid > HvVsock.VSOCK_CID_HOST

let private isValidSlice (buf: byte[]) (off: int) (len: int) : bool =
    off >= 0 && len >= 0 && off <= buf.Length && len <= buf.Length - off

let createGuestStream (guestCid: uint64) (localPort: uint32) (hostPort: uint32) : GuestStream =
    { GuestCid = guestCid
      LocalPort = localPort
      HostPort = hostPort
      State = Idle
      BufAlloc = uint32 GUEST_RX_BUF_BYTES
      RxCnt = 0u
      FwdCnt = 0u
      LastFwdCntSent = 0u
      TxCnt = 0u
      PeerBufAlloc = 0u
      PeerFwdCnt = 0u
      CreditUpdatePending = false
      NeedCreditRequest = false
      ResetSeen = false
      RxBuf = Array.zeroCreate<byte> GUEST_RX_BUF_BYTES
      RxHead = 0
      RxTail = 0
      RxCount = 0 }

let guestResetStream (s: GuestStream) : unit =
    s.State <- Closed
    s.ResetSeen <- true
    s.NeedCreditRequest <- false
    s.CreditUpdatePending <- false

let guestRxFree (s: GuestStream) : uint32 =
    HvVsock.creditFree s.BufAlloc s.RxCnt s.FwdCnt

let guestPeerFree (s: GuestStream) : uint32 =
    match s.State with
    | Connected -> HvVsock.creditFree s.PeerBufAlloc s.TxCnt s.PeerFwdCnt
    | _ -> 0u

let guestBuildHdr (s: GuestStream) (op: int) (len: uint32) (flags: uint32) : HvVsock.VsockHdr =
    { SrcCid = s.GuestCid
      DstCid = HvVsock.VSOCK_CID_HOST
      SrcPort = s.LocalPort
      DstPort = s.HostPort
      Len = len
      Type = uint16 HvVsock.VIRTIO_VSOCK_TYPE_STREAM
      Op = uint16 op
      Flags = flags
      BufAlloc = s.BufAlloc
      FwdCnt = s.FwdCnt }

let guestBeginConnect (s: GuestStream) : HvVsock.VsockHdr option =
    if not (guestIsValidCid s.GuestCid) || s.State <> Idle then
        None
    else
        s.State <- Connecting
        s.LastFwdCntSent <- s.FwdCnt
        s.CreditUpdatePending <- false
        Some (guestBuildHdr s HvVsock.OP_REQUEST 0u 0u)

let private rxAppend (s: GuestStream) (src: byte[]) (srcOff: int) (len: int) : unit =
    let mutable i = 0
    while i < len do
        s.RxBuf.[s.RxHead] <- src.[srcOff + i]
        s.RxHead <- (s.RxHead + 1) % GUEST_RX_BUF_BYTES
        i <- i + 1
    s.RxCount <- s.RxCount + len
    s.RxCnt <- s.RxCnt + uint32 len

let guestReadRx (s: GuestStream) (dst: byte[]) (dstOff: int) (len: int) : int =
    if not (isValidSlice dst dstOff len) then
        -1
    elif len = 0 || s.RxCount = 0 then
        0
    else
        let n = if len < s.RxCount then len else s.RxCount
        let mutable i = 0
        while i < n do
            dst.[dstOff + i] <- s.RxBuf.[s.RxTail]
            s.RxBuf.[s.RxTail] <- 0uy
            s.RxTail <- (s.RxTail + 1) % GUEST_RX_BUF_BYTES
            i <- i + 1
        s.RxCount <- s.RxCount - n
        s.FwdCnt <- s.FwdCnt + uint32 n
        if (s.FwdCnt - s.LastFwdCntSent) <> 0u then
            s.CreditUpdatePending <- true
        n

let guestShouldSendCreditUpdate (s: GuestStream) : bool =
    match s.State with
    | Connected ->
        let delta = s.FwdCnt - s.LastFwdCntSent
        s.CreditUpdatePending && delta >= uint32 (GUEST_RX_BUF_BYTES / 4)
    | _ -> false

let guestMarkCreditSent (s: GuestStream) : unit =
    s.LastFwdCntSent <- s.FwdCnt
    s.CreditUpdatePending <- false

let guestBuildCreditUpdate (s: GuestStream) : HvVsock.VsockHdr option =
    match s.State with
    | Connected ->
        guestMarkCreditSent s
        Some (guestBuildHdr s HvVsock.OP_CREDIT_UPDATE 0u 0u)
    | _ -> None

let guestBuildCreditRequest (s: GuestStream) : HvVsock.VsockHdr option =
    match s.State with
    | Connected ->
        s.NeedCreditRequest <- false
        guestMarkCreditSent s
        Some (guestBuildHdr s HvVsock.OP_CREDIT_REQUEST 0u 0u)
    | _ -> None

let guestBuildShutdown (s: GuestStream) (flags: uint32) : HvVsock.VsockHdr =
    s.State <- Closed
    guestMarkCreditSent s
    guestBuildHdr s HvVsock.OP_SHUTDOWN 0u flags

let guestBuildReset (s: GuestStream) : HvVsock.VsockHdr =
    s.State <- Closed
    s.ResetSeen <- true
    { SrcCid = s.GuestCid
      DstCid = HvVsock.VSOCK_CID_HOST
      SrcPort = s.LocalPort
      DstPort = s.HostPort
      Len = 0u
      Type = uint16 HvVsock.VIRTIO_VSOCK_TYPE_STREAM
      Op = uint16 HvVsock.OP_RST
      Flags = 0u
      BufAlloc = 0u
      FwdCnt = 0u }

// Reserve up to wantLen bytes of peer TX credit and build an OP_RW header.
// Returns None when not connected, wantLen <= 0, or peer window is full
// (in which case NeedCreditRequest is set).
let guestPrepareTxChunk (s: GuestStream) (wantLen: int) : HvVsock.VsockHdr option =
    match s.State with
    | Connected when wantLen > 0 ->
        let freeU = guestPeerFree s
        let capU = if freeU > uint32 HvVsock.maxPayloadBytes then uint32 HvVsock.maxPayloadBytes else freeU
        let wantU = uint32 wantLen
        let nU = if wantU < capU then wantU else capU
        if nU = 0u then
            s.NeedCreditRequest <- true
            None
        else
            s.TxCnt <- s.TxCnt + nU
            s.NeedCreditRequest <- false
            guestMarkCreditSent s
            Some (guestBuildHdr s HvVsock.OP_RW nU 0u)
    | _ -> None

// Return codes:
//   0 = accepted control packet (credit update / ignored)
//   1 = accepted OP_RESPONSE (stream now Connected)
//   2 = accepted OP_RW payload (appended to RxBuf)
//   3 = peer sent OP_CREDIT_REQUEST (caller should reply OP_CREDIT_UPDATE)
//   4 = peer sent OP_RST or OP_SHUTDOWN (stream now Closed)
//  -1 = rejected / protocol violation (fail closed; caller may send OP_RST)
let guestOnRxPacket (s: GuestStream) (hdr: HvVsock.VsockHdr) (payload: byte[]) (payloadOff: int) : int =
    let op = int hdr.Op
    if not (HvVsock.isValidType hdr.Type) || not (HvVsock.isValidOp hdr.Op) ||
       hdr.Len > uint32 HvVsock.maxPayloadBytes then
        -1
    elif not (guestIsValidCid s.GuestCid) ||
         hdr.SrcCid <> HvVsock.VSOCK_CID_HOST || hdr.DstCid <> s.GuestCid ||
         hdr.SrcPort <> s.HostPort || hdr.DstPort <> s.LocalPort then
        -1
    elif op <> HvVsock.OP_RW && hdr.Len <> 0u then
        s.State <- Closed
        -1
    elif hdr.Len > 0u && not (isValidSlice payload payloadOff (int hdr.Len)) then
        s.State <- Closed
        -1
    else
        s.PeerBufAlloc <- hdr.BufAlloc
        s.PeerFwdCnt <- hdr.FwdCnt
        if op = HvVsock.OP_RST then
            s.State <- Closed
            s.ResetSeen <- true
            4
        elif op = HvVsock.OP_SHUTDOWN then
            s.State <- Closed
            4
        elif op = HvVsock.OP_RESPONSE then
            match s.State with
            | Connecting ->
                s.State <- Connected
                1
            | _ ->
                s.State <- Closed
                -1
        elif op = HvVsock.OP_RW then
            match s.State with
            | Connected ->
                let availU = guestRxFree s
                if hdr.Len > availU then
                    // Peer violated advertised receive window: fail closed.
                    s.State <- Closed
                    -1
                else
                    if hdr.Len > 0u then
                        rxAppend s payload payloadOff (int hdr.Len)
                    2
            | _ ->
                s.State <- Closed
                -1
        elif op = HvVsock.OP_CREDIT_REQUEST then
            match s.State with
            | Connected -> 3
            | _ ->
                s.State <- Closed
                -1
        elif op = HvVsock.OP_CREDIT_UPDATE then
            match s.State with
            | Connected -> 0
            | _ -> -1
        else
            // OP_REQUEST or unknown op on a client-only stream: fail closed.
            s.State <- Closed
            -1

let guestOnRxFrame (s: GuestStream) (frame: byte[]) (off: int) (len: int) : int =
    if off < 0 || len < HvVsock.hdrSize || off > frame.Length || len > frame.Length - off then
        -1
    else
        match HvVsock.decodeHdr frame off with
        | None -> -1
        | Some hdr ->
            if len - HvVsock.hdrSize <> int hdr.Len then
                s.State <- Closed
                -1
            else
                guestOnRxPacket s hdr frame (off + HvVsock.hdrSize)

#if HOST_TEST
let seedGuestCredits
    (s: GuestStream)
    (txCnt: uint32)
    (rxCnt: uint32)
    (fwdCnt: uint32)
    (peerBufAlloc: uint32)
    (peerFwdCnt: uint32)
    : unit =
    s.TxCnt <- txCnt
    s.RxCnt <- rxCnt
    s.FwdCnt <- fwdCnt
    s.LastFwdCntSent <- fwdCnt
    s.PeerBufAlloc <- peerBufAlloc
    s.PeerFwdCnt <- peerFwdCnt
    s.CreditUpdatePending <- false
#endif

// ============================================================================
// Modern virtio 1.0 PCI transport (kernel only)
// ============================================================================

#if !HOST_TEST

let private vsockRxSlots = 16
let private vsockRxSlotBytes = 4096<bytes>
let private vsockTxSlots = 4
// Each TX slot holds 44-byte virtio_vsock_hdr + up to 65536-byte payload (65580 bytes <= 17 pages).
let private vsockTxSlotPages = 17
let private vsockTxSlotBytes = (vsockTxSlotPages * 4096) * 1<bytes>
let private vsockEvtSlots = 4
let private vsockEvtStride = 64<bytes>

// Module-level mutables: scalars, KPtr raw pages, and MmioBase ONLY.
let mutable vsockFound = 0
let mutable vsockReady = 0
let mutable private vsockIrq = 0<irqwait>
let mutable private vsockIsr = mmioOf 0L
let mutable private vsockPin = 0<regoff>
let mutable vsockBus = 0
let mutable vsockDev = 0
let mutable vsockFunc = 0
let mutable vsockCommon : MmioBase = mmioOf 0L
let mutable vsockNotify : MmioBase = mmioOf 0L
let mutable vsockDevice : MmioBase = mmioOf 0L
let mutable vsockRxNotify : MmioBase = mmioOf 0L
let mutable vsockTxNotify : MmioBase = mmioOf 0L
let mutable vsockEvtNotify : MmioBase = mmioOf 0L
let mutable vsockNotifyMul = 0
let mutable vsockGuestCid = 0UL
let mutable vsockRxQSize = 0
let mutable vsockTxQSize = 0
let mutable vsockEvtQSize = 0

// Raw DMA pools and descriptor->slot maps (all KPtr pages).
let mutable private vsockRxPool : KPtr = kptrNull
let mutable private vsockTxPool : KPtr = kptrNull
let mutable private vsockEvtPool : KPtr = kptrNull
let mutable private vsockMetaPage : KPtr = kptrNull
// Layout of vsockMetaPage (4096 bytes):
//   [0..1023]    rxDescToSlot  (256 * int32)
//   [1024..2047] txDescToSlot  (256 * int32)
//   [2048..3071] evtDescToSlot (256 * int32)
//   [3072..3199] txSlotBusy    (32 * int32)
let private metaRxDescOff = 0<bytes>
let private metaTxDescOff = 1024<bytes>
let private metaEvtDescOff = 2048<bytes>
let private metaTxBusyOff = 3072<bytes>

let private vsockFindDevCfgLen (bus: int) (dev: int) (func: int) : int =
    let status = pciRead16 bus dev func 0x06
    if status &&& 0x10 = 0 then 0
    else
        let mutable ptr = pciRead8 bus dev func 0x34 &&& 0xFC
        let mutable result = 0
        let mutable safety = 48
        while ptr <> 0 && result = 0 && safety > 0 do
            let capId = pciRead8 bus dev func ptr
            if capId = 0x09 then
                let ct = pciRead8 bus dev func (ptr + 3)
                let capLen = pciRead8 bus dev func (ptr + 2)
                if ct = 4 && capLen >= 16 then
                    result <- pciRead32 bus dev func (ptr + 12)
            ptr <- pciRead8 bus dev func (ptr + 1) &&& 0xFC
            safety <- safety - 1
        result

let vsockFind () : bool =
    if vsockFound <> 0 then true
    else
        let i = pciFindId VIRTIO_VSOCK_VENDOR VIRTIO_VSOCK_DEVICE 0
        if i >= 0 then
            vsockBus <- pciBusOf i
            vsockDev <- pciDevOf i
            vsockFunc <- pciFnOf i
            vsockFound <- 1
            true
        else
            false

let private vsockRxSlotPtr (slot: int) : KPtr =
    kAdd vsockRxPool (slot * vsockRxSlotBytes)

let private vsockTxSlotPtr (slot: int) : KPtr =
    kAdd vsockTxPool (slot * vsockTxSlotBytes)

let private vsockEvtSlotPtr (slot: int) : KPtr =
    kAdd vsockEvtPool (slot * vsockEvtStride)

let private vsockWriteHdrK (dst: KPtr) (hdr: HvVsock.VsockHdr) (scratch44: byte[]) : bool =
    if HvVsock.encodeHdr hdr scratch44 0 then
        let mutable i = 0
        while i < HvVsock.hdrSize do
            kWr8 dst (i * 1<bytes>) (int scratch44.[i] &&& 0xFF)
            i <- i + 1
        true
    else
        false

let private vsockPostRxDesc (di: int) (slot: int) : unit =
    let p = vsockRxSlotPtr slot
    kWr32 vsockMetaPage (metaRxDescOff + (di * 4<bytes>)) slot
    vqSetDescD VQ_RX_SLOT di (dmaOfKva p) vsockRxSlotBytes 2
    vqPushAvail VQ_RX_SLOT di

let private vsockPostEvtDesc (di: int) (slot: int) : unit =
    let p = vsockEvtSlotPtr slot
    kWr32 vsockMetaPage (metaEvtDescOff + (di * 4<bytes>)) slot
    vqSetDescD VQ_EVENT_SLOT di (dmaOfKva p) 4<bytes> 2
    vqPushAvail VQ_EVENT_SLOT di

let private vsockPrefillRx () : unit =
    let count = if vsockRxQSize < vsockRxSlots then vsockRxQSize else vsockRxSlots
    let mutable posted = 0
    let mutable slot = 0
    while slot < count do
        let di = vqAllocDescQ VQ_RX_SLOT
        if di >= 0 && di < 256 then
            vsockPostRxDesc di slot
            posted <- posted + 1
        elif di >= 0 then
            vqFreeDescQ VQ_RX_SLOT di
        slot <- slot + 1
    if posted > 0 then
        regWr16 vsockRxNotify 0<regoff> Q_RX

let private vsockPrefillEvt () : unit =
    let count = if vsockEvtQSize < vsockEvtSlots then vsockEvtQSize else vsockEvtSlots
    let mutable posted = 0
    let mutable slot = 0
    while slot < count do
        let di = vqAllocDescQ VQ_EVENT_SLOT
        if di >= 0 && di < 256 then
            vsockPostEvtDesc di slot
            posted <- posted + 1
        elif di >= 0 then
            vqFreeDescQ VQ_EVENT_SLOT di
        slot <- slot + 1
    if posted > 0 then
        regWr16 vsockEvtNotify 0<regoff> Q_EVENT

// The queues share one consumer. For legacy PCI delivery the level ISR
// masks before EOI; acknowledge the device before unmasking the line.
let private vsockRoute (b: Bdf) msix =
    let w = irqWaitAlloc ()
    let vector = irqWaitVector w
    if msix then
        msixSetVector b 0 vector (rtLapicId ())
        vsockIrq <- w
    else
        let route = pciIntxRoute None b
        let pin = (route &&& 0xFFFFFF) - acpiIoapicGsiBase
        let isr = virtioPciFindCfgM vsockBus vsockDev vsockFunc 3
        ioapicInit ()
        if route >= 0 && pin >= 0 && pin <= ioapicMaxRedir && ioapicBaseM () <> mmioOf 0L &&
           isr <> mmioOf 0L && ioapicRead (0x10 + pin * 2) &&& 0x10000 <> 0 then
            vsockPin <- 0x10<regoff> + pin * 2<regoff>
            vsockIsr <- isr
            irqWaitMaskIoapic w (ioapicBaseM ()) (ioapicLock ()) vsockPin (int vector ||| 0x1A000)
            ioapicWriteReg (vsockPin + 1<regoff>) (rtLapicId () <<< 24)
            ioapicWriteReg vsockPin (int vector ||| 0xA000)
            pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~0x400)
            vsockIrq <- w
        else irqWaitFree w true |> ignore
    vsockIrq <> 0<irqwait>

let private vsockInterrupt () =
    Wrap(WaitIrq vsockIrq, fun _ ->
        if vsockPin <> 0<regoff> then
            regRd8 vsockIsr 0<regoff> |> ignore
            ioapicWriteReg vsockPin (int (irqWaitVector vsockIrq) ||| 0xA000)
        1)

// A nested TX-space wait may have consumed a shared IRQ for RX or reset.
// Always inspect those used indices before parking the outer consumer.
let vsockWait extra deadline =
    if vqUsedPending VQ_RX_SLOT <> 0 || vqUsedPending VQ_EVENT_SLOT <> 0 then
        procCheckpoint () |> ignore
        1
    else syncUntil (Choose(extra, vsockInterrupt ())) deadline

let vsockInit () : bool =
    if vsockReady <> 0 then true
    elif not (vsockFind ()) then false
    else
        pciEnableMemoryBusMaster vsockBus vsockDev vsockFunc
        vsockCommon <- virtioPciFindCfgM vsockBus vsockDev vsockFunc 1
        vsockNotify <- virtioPciFindCfgM vsockBus vsockDev vsockFunc 2
        vsockDevice <- virtioPciFindCfgM vsockBus vsockDev vsockFunc 4
        vsockNotifyMul <- virtioNotifyMul vsockBus vsockDev vsockFunc
        let devCfgLen = vsockFindDevCfgLen vsockBus vsockDev vsockFunc
        if vsockCommon = mmioOf 0L || vsockNotify = mmioOf 0L || vsockDevice = mmioOf 0L ||
           vsockNotifyMul <= 0 || devCfgLen < HvVsock.guestCidConfigSize then
            putS "[VSOCK] missing modern PCI caps\n"
            false
        else
            let mutable cfg = regStruct<VirtioCommonCfg> vsockCommon
            cfg.deviceStatus <- 0uy
            // Negotiate VIRTIO_F_VERSION_1 (bit 32 -> hi word bit 0); stream-only.
            let struct (ok, _) = virtioModernNegotiateM vsockCommon 0 1
            if not ok then
                putS "[VSOCK] feature negotiation failed\n"
                false
            else
                kZero (vqCtxK VQ_RX_SLOT) vqCtxStride
                kZero (vqCtxK VQ_TX_SLOT) vqCtxStride
                kZero (vqCtxK VQ_EVENT_SLOT) vqCtxStride
                let b = bdfOf vsockBus vsockDev vsockFunc
                let msix = msixCount b > 0 && msixOn b
                let vector = if msix then 0 else -1
                vsockRxQSize <- vqInitQueueModernVectorM VQ_RX_SLOT vsockCommon Q_RX vector
                if vsockRxQSize > 0 then
                    vsockRxNotify <- vqSelectedNotifyM vsockCommon vsockNotify vsockNotifyMul
                vsockTxQSize <- vqInitQueueModernVectorM VQ_TX_SLOT vsockCommon Q_TX vector
                if vsockTxQSize > 0 then
                    vsockTxNotify <- vqSelectedNotifyM vsockCommon vsockNotify vsockNotifyMul
                vsockEvtQSize <- vqInitQueueModernVectorM VQ_EVENT_SLOT vsockCommon Q_EVENT vector
                if vsockEvtQSize > 0 then
                    vsockEvtNotify <- vqSelectedNotifyM vsockCommon vsockNotify vsockNotifyMul
                if vsockRxQSize <= 0 || vsockTxQSize <= 0 || vsockEvtQSize <= 0 then
                    putS "[VSOCK] queue init failed\n"
                    cfg.deviceStatus <- 0x83uy
                    false
                else
                    vsockMetaPage <- vqAllocPages 1<pages>
                    vsockRxPool <- vqAllocPages (vsockRxSlots * 1<pages>)
                    vsockTxPool <- vqAllocPages ((vsockTxSlots * vsockTxSlotPages) * 1<pages>)
                    vsockEvtPool <- vqAllocPages 1<pages>
                    if vsockMetaPage = kptrNull || vsockRxPool = kptrNull ||
                       vsockTxPool = kptrNull || vsockEvtPool = kptrNull then
                        putS "[VSOCK] DMA alloc failed\n"
                        cfg.deviceStatus <- 0x83uy
                        false
                    else
                        let cidLo = u32ToI64 (regRd32 vsockDevice 0<regoff>)
                        let cidHi = u32ToI64 (regRd32 vsockDevice 4<regoff>)
                        let cid = uint64 (cidLo ||| (cidHi <<< 32))
                        if not (guestIsValidCid cid) then
                            putS "[VSOCK] invalid guest_cid\n"
                            cfg.deviceStatus <- 0x83uy
                            false
                        elif not (vsockRoute b msix) then
                            putS "[VSOCK] no usable interrupt route\n"
                            cfg.deviceStatus <- 0x83uy
                            false
                        else
                            vsockGuestCid <- cid
                            // DRIVER_OK after all queues are initialized.
                            cfg.deviceStatus <- 15uy
                            vsockPrefillRx ()
                            vsockPrefillEvt ()
                            vsockReady <- 1
                            putS "[VSOCK] ready cid="
                            putdU (int64 cid)
                            putS " q="
                            putd vsockRxQSize
                            putc 47
                            putd vsockTxQSize
                            putc 47
                            putd vsockEvtQSize
                            nl ()
                            true

let vsockReclaimTx () : unit =
    if vsockReady <> 0 then
        let mutable di = vqPollUsed VQ_TX_SLOT
        while di >= 0 do
            if di < 256 then
                let slot = kRd32 vsockMetaPage (metaTxDescOff + (di * 4<bytes>))
                if slot >= 0 && slot < vsockTxSlots then
                    kWr32 vsockMetaPage (metaTxBusyOff + (slot * 4<bytes>)) 0
            vqFreeDescQ VQ_TX_SLOT di
            di <- vqPollUsed VQ_TX_SLOT

let private vsockAcquireTxSlot (dl: Deadline) : int =
    let mutable found = -1
    let mutable stopped = false
    while found < 0 && not stopped do
        vsockReclaimTx ()
        let mutable s = 0
        while s < vsockTxSlots && found < 0 do
            if kRd32 vsockMetaPage (metaTxBusyOff + (s * 4<bytes>)) = 0 then
                kWr32 vsockMetaPage (metaTxBusyOff + (s * 4<bytes>)) 1
                found <- s
            s <- s + 1
        if found < 0 then
            if deadlinePassed dl then stopped <- true
            else syncUntil (vsockInterrupt ()) dl |> ignore
    found

let vsockSendPacketK (hdr: HvVsock.VsockHdr) (payloadK: KPtr) (payloadLen: int) (scratch44: byte[]) (dl: Deadline) : bool =
    if vsockReady = 0 || payloadLen < 0 || payloadLen > HvVsock.maxPayloadBytes || int hdr.Len <> payloadLen then
        false
    else
        let slot = vsockAcquireTxSlot dl
        if slot < 0 then false
        else
            let dst = vsockTxSlotPtr slot
            if not (vsockWriteHdrK dst hdr scratch44) then
                kWr32 vsockMetaPage (metaTxBusyOff + (slot * 4<bytes>)) 0
                false
            else
                if payloadLen > 0 then
                    kCopy (kAdd dst (HvVsock.hdrSize * 1<bytes>)) payloadK (payloadLen * 1<bytes>)
                let di = vqAllocDescQ VQ_TX_SLOT
                if di < 0 || di >= 256 then
                    if di >= 0 then vqFreeDescQ VQ_TX_SLOT di
                    kWr32 vsockMetaPage (metaTxBusyOff + (slot * 4<bytes>)) 0
                    false
                else
                    kWr32 vsockMetaPage (metaTxDescOff + (di * 4<bytes>)) slot
                    let totalLen = (HvVsock.hdrSize + payloadLen) * 1<bytes>
                    vqSetDescD VQ_TX_SLOT di (dmaOfKva dst) totalLen 0
                    vqPushAvail VQ_TX_SLOT di
                    regWr16 vsockTxNotify 0<regoff> Q_TX
                    true

let vsockSendCtrl (hdr: HvVsock.VsockHdr) (scratch44: byte[]) (dl: Deadline) : bool =
    vsockSendPacketK hdr kptrNull 0 scratch44 dl

let vsockSendPacketBytes (hdr: HvVsock.VsockHdr) (payload: byte[]) (off: int) (len: int) (scratch44: byte[]) (dl: Deadline) : bool =
    if vsockReady = 0 || len < 0 || len > HvVsock.maxPayloadBytes ||
       int hdr.Len <> len || not (isValidSlice payload off len) then
        false
    else
        let slot = vsockAcquireTxSlot dl
        if slot < 0 then false
        else
            let dst = vsockTxSlotPtr slot
            if not (vsockWriteHdrK dst hdr scratch44) then
                kWr32 vsockMetaPage (metaTxBusyOff + (slot * 4<bytes>)) 0
                false
            else
                let pDst = kAdd dst (HvVsock.hdrSize * 1<bytes>)
                let mutable i = 0
                while i < len do
                    kWr8 pDst (i * 1<bytes>) (int payload.[off + i] &&& 0xFF)
                    i <- i + 1
                let di = vqAllocDescQ VQ_TX_SLOT
                if di < 0 || di >= 256 then
                    if di >= 0 then vqFreeDescQ VQ_TX_SLOT di
                    kWr32 vsockMetaPage (metaTxBusyOff + (slot * 4<bytes>)) 0
                    false
                else
                    kWr32 vsockMetaPage (metaTxDescOff + (di * 4<bytes>)) slot
                    let totalLen = (HvVsock.hdrSize + len) * 1<bytes>
                    vqSetDescD VQ_TX_SLOT di (dmaOfKva dst) totalLen 0
                    vqPushAvail VQ_TX_SLOT di
                    regWr16 vsockTxNotify 0<regoff> Q_TX
                    true

// Drain the virtio-vsock event queue. Returns true if TRANSPORT_RESET arrived.
let vsockPollEvent () : bool =
    if vsockReady = 0 then false
    else
        let mutable resetSeen = false
        let mutable reposted = 0
        let mutable budget = vsockEvtSlots
        let mutable di = vqPollUsed VQ_EVENT_SLOT
        while di >= 0 do
            let slot = if di < 256 then kRd32 vsockMetaPage (metaEvtDescOff + (di * 4<bytes>)) else -1
            if slot >= 0 && slot < vsockEvtSlots then
                let evLen = vqUsedLenQ VQ_EVENT_SLOT
                if evLen >= 4 then
                    let id = uint32 (kRd32 (vsockEvtSlotPtr slot) 0<bytes>)
                    if id = VIRTIO_VSOCK_EVENT_TRANSPORT_RESET then
                        resetSeen <- true
                vsockPostEvtDesc di slot
                reposted <- reposted + 1
            else
                vqFreeDescQ VQ_EVENT_SLOT di
            budget <- budget - 1
            di <- if budget > 0 then vqPollUsed VQ_EVENT_SLOT else -1
        if reposted > 0 then
            regWr16 vsockEvtNotify 0<regoff> Q_EVENT
        resetSeen

// Drain completed RX descriptors, feed packets into `s`, re-post buffers,
// and reply to OP_CREDIT_REQUEST / protocol errors.
// Returns count of processed packets (or -1 if stream closed / reset).
let vsockPollRx (s: GuestStream) (rxScratch: byte[]) (hdrScratch: byte[]) : int =
    if vsockReady = 0 then -1
    else
        vsockReclaimTx ()
        let mutable handled = 0
        let mutable reposted = 0
        let mutable sendCreditUpdate = false
        let mutable sendReset = false
        let mutable budget = vsockRxSlots
        let mutable di = vqPollUsed VQ_RX_SLOT
        while di >= 0 do
            let slot = if di < 256 then kRd32 vsockMetaPage (metaRxDescOff + (di * 4<bytes>)) else -1
            if slot >= 0 && slot < vsockRxSlots then
                let usedLen = vqUsedLenQ VQ_RX_SLOT
                let cap = if rxScratch.Length < int vsockRxSlotBytes then rxScratch.Length else int vsockRxSlotBytes
                if usedLen >= HvVsock.hdrSize && usedLen <= cap then
                    let src = vsockRxSlotPtr slot
                    let mutable i = 0
                    while i < usedLen do
                        rxScratch.[i] <- byte (kRd8 src (i * 1<bytes>) &&& 0xFF)
                        i <- i + 1
                    let rc = guestOnRxFrame s rxScratch 0 usedLen
                    if rc = 3 then sendCreditUpdate <- true
                    elif rc = -1 && s.State = Closed then sendReset <- true
                    handled <- handled + 1
                vsockPostRxDesc di slot
                reposted <- reposted + 1
            else
                vqFreeDescQ VQ_RX_SLOT di
            budget <- budget - 1
            di <- if budget > 0 then vqPollUsed VQ_RX_SLOT else -1
        if reposted > 0 then
            regWr16 vsockRxNotify 0<regoff> Q_RX
        if sendReset then
            vsockSendCtrl (guestBuildReset s) hdrScratch (deadlineInUs 100000L<us>) |> ignore
        elif sendCreditUpdate then
            match guestBuildCreditUpdate s with
            | Some h -> vsockSendCtrl h hdrScratch (deadlineInUs 100000L<us>) |> ignore
            | None -> ()
        if s.State = Closed then -1 else handled

let vsockSendStreamK (s: GuestStream) (src: KPtr) (len: int) (rxScratch: byte[]) (hdrScratch: byte[]) (dl: Deadline) : bool =
    if vsockReady = 0 || len < 0 then false
    else
        let mutable off = 0
        let mutable ok = true
        let mutable creditReqSent = false
        while ok && off < len do
            if vsockPollEvent () then
                guestResetStream s
                ok <- false
            else
                let _ = vsockPollRx s rxScratch hdrScratch
                if s.State <> Connected then
                    ok <- false
                else
                    match guestPrepareTxChunk s (len - off) with
                    | Some hdr ->
                        let chunkLen = int hdr.Len
                        if not (vsockSendPacketK hdr (kAdd src (off * 1<bytes>)) chunkLen hdrScratch dl) then
                            ok <- false
                        else
                            off <- off + chunkLen
                            creditReqSent <- false
                    | None ->
                        if deadlinePassed dl then
                            ok <- false
                        else
                            if s.NeedCreditRequest && not creditReqSent then
                                match guestBuildCreditRequest s with
                                | Some ch ->
                                    vsockSendCtrl ch hdrScratch (deadlineInUs 100000L<us>) |> ignore
                                    creditReqSent <- true
                                | None -> ()
                            vsockWait Never dl |> ignore
        ok

let vsockSendStreamBytes (s: GuestStream) (data: byte[]) (dataOff: int) (len: int) (rxScratch: byte[]) (hdrScratch: byte[]) (dl: Deadline) : bool =
    if vsockReady = 0 || not (isValidSlice data dataOff len) then false
    else
        let mutable off = 0
        let mutable ok = true
        let mutable creditReqSent = false
        while ok && off < len do
            if vsockPollEvent () then
                guestResetStream s
                ok <- false
            else
                let _ = vsockPollRx s rxScratch hdrScratch
                if s.State <> Connected then
                    ok <- false
                else
                    match guestPrepareTxChunk s (len - off) with
                    | Some hdr ->
                        let chunkLen = int hdr.Len
                        if not (vsockSendPacketBytes hdr data (dataOff + off) chunkLen hdrScratch dl) then
                            ok <- false
                        else
                            off <- off + chunkLen
                            creditReqSent <- false
                    | None ->
                        if deadlinePassed dl then
                            ok <- false
                        else
                            if s.NeedCreditRequest && not creditReqSent then
                                match guestBuildCreditRequest s with
                                | Some ch ->
                                    vsockSendCtrl ch hdrScratch (deadlineInUs 100000L<us>) |> ignore
                                    creditReqSent <- true
                                | None -> ()
                            vsockWait Never dl |> ignore
        ok

#endif
