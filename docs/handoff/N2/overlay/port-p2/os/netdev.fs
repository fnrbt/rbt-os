[<AutoOpen>]
module Netdev

// ============================================================================
// netdev: the contract between NIC driver procs (igc, rtl8125, virtio-net)
// and the network stack proc (net.fs / udp.fs / tcp.fs).  v3 (track N2,
// agreed with I and L).
//
// Architecture rule: procs interact ONLY through rings + buf handles.  So:
//   * A driver proc owns its hardware and its own rings; it never touches
//     stack state.  The stack proc owns every table below the "stack side"
//     line; nobody else reads or writes them.
//   * The only boot-time shared object is the registration ring ndRegRing
//     (+ its producer lock), created by ndInit before any proc is spawned
//     and never changed afterwards.
//   * A driver announces each device with a NETDEV_REGISTER message on
//     ndRegRing, carrying its four rings: TX (stack -> driver frames), RX
//     (driver -> stack frames), CTL (stack -> driver control words) and EVT
//     (driver -> stack LINK / STATS messages).
//   * Message payloads are [<Struct>] records of scalars and ring/buf
//     handles at ndFrame (structAt), ready for K's [<Message(kind)>] types.
//   * The stack assigns the device index nd in registration order; drivers
//     never need it.
//
// Designed against three dissimilar devices:
//   igc       advanced descriptors, context descriptor for offload, RX tail
//             doorbell, MSI-X queue/other vectors, 4 queues + RSS (internal)
//   rtl8125   ownership-bit rings (no RX doorbell), offload bits in the data
//             descriptor (TCPHO), RX FCS appended, single vector
//   virtio    virtqueues, 12-byte virtio-net header in front of the frame
//
// Buf layout (every netdev buf; one frame or one message per buf):
//   +0   flags   TX: ndfTx*   RX: ndfRx*   ndfMsg = message (not a frame)
//   +4   aux     TX: TSO MSS (bits 0-15) | VLAN TCI (bits 16-31)
//                RX: VLAN TCI (bits 16-31) when ndfRxVlan
//                message: message kind (ndMsg*)
//   +8   nd      device index, stamped by the stack (RX on receipt, TX on send)
//   +12  l3off | l4off << 8 (TX with offload; 0 = driver parses)
//   +16  RSS/flow hash when ndfRxHash
//   +20  driver header area (virtio-net: 12 bytes, right before the frame)
//   +32  frame (Ethernet header first) or message payload; bufLen = its length
//
// Ownership: a handle on a ring moves its reference to the reader.  The
// driver releases TX bufs when the hardware is done (or drops them while the
// link is down); the stack releases RX bufs.  A stack that keeps a TX buf
// (TCP retransmit) bufRetain's first.
//
// Checksum convention (TX, ndfTxL4Csum): the stack leaves the TCP/UDP
// pseudo-header sum (incl. L4 length; for TSO without it) in the L4 checksum
// field, as Linux does for CHECKSUM_PARTIAL.  The stack only sets offload
// flags the device's caps announce; ndSwCsum is the software fallback.
// RX frames come without FCS; a VLAN tag is inline or stripped (ndfRxVlan).
//
// Waiting: the stack waits on ndStackEvent () (registration ring + every RX
// ring, each wrapped so the result says which device); it rebuilds the event
// when ndEventGen changes (a device registered).  Drivers keep their own
// wait strategy (MSI-X / MSI / INTx-IOAPIC / polling).
// ============================================================================

let ndMax = 4

// ---- buf layout -------------------------------------------------------------
let ndOffFlags = 0
let ndOffAux = 4
let ndOffDev = 8
let ndOffHdrs = 12
let ndOffHash = 16
let ndOffDrv = 20
let ndHeadroom = 32
let ndBufBytes = 2048 + ndHeadroom      // one standard frame (1518 + VLAN) per buf
let ndTsoBufBytes = 65536 + ndHeadroom  // a TSO super-frame (physically contiguous pages)

// TX flags
let ndfTxIpCsum = 1          // insert IPv4 header checksum
let ndfTxL4Csum = 2          // insert TCP/UDP checksum (pseudo-header sum WITH length in field)
// TCP segmentation, MSS in aux bits 0-15.  Requires the +12 l3/l4 offsets.  The
// L4 field holds the pseudo-header sum WITHOUT the length; IP total length/id
// are the first segment's (fixed up per segment).  PSH/FIN only on the last
// segment, CWR only on the first.
let ndfTxTso = 4
let ndfTxVlan = 8            // insert 802.1Q tag, TCI in aux bits 16-31
// RX flags
let ndfRxIpOk = 1            // IPv4 header checksum verified good
let ndfRxL4Ok = 2            // TCP/UDP checksum verified good
let ndfRxIpBad = 4
let ndfRxL4Bad = 8
let ndfRxVlan = 16           // tag stripped, TCI in aux bits 16-31
let ndfRxHash = 32           // +16 holds the RSS/flow hash
// either direction
let ndfMsg = 0x100           // status message, payload at +32, kind in aux

// offload capabilities
let ndCapTxIpCsum = 1
let ndCapTxL4Csum = 2        // IPv4 TCP/UDP
let ndCapTxL4Csum6 = 4       // IPv6 TCP/UDP
let ndCapTso4 = 8
let ndCapTso6 = 16
let ndCapRxCsum = 32
let ndCapVlanTx = 64
let ndCapVlanRx = 128
let ndCapMulticastHash = 256
let ndCapRss = 512           // hashes flows over rxQueues HW queues, RSS hash at +16 (ndfRxHash)

// device kinds
let ndKindVirtio = 1
let ndKindIgc = 2
let ndKindRtl8125 = 3
let ndKindVmNet = 4          // a VMM's virtio-net backend (track H): static address, no DHCP
let ndKindWifi = 5           // a Wi-Fi station (track WF): 802.3 frames, link up once the port is authorized

// message kinds (aux of a ndfMsg buf) and payload offsets (from ndFrame)
let ndMsgRegister = 1        // on ndRegRing
let ndMsgLink = 2            // on the device's EVT ring
let ndMsgStats = 3           // on the device's EVT ring
let ndMsgUnregister = 4      // on the device's EVT ring, the driver's last message
// Message payloads (at ndFrame of a ndfMsg buf)
[<Struct; RawOverlay>]
type NdRegisterMsg = {
    mutable kind: int            // ndKind*
    mutable caps: int            // ndCap*
    mutable mtu: int
    mutable bdf: int             // bus << 8 | dev << 3 | fn
    mutable macLo: int           // MAC bytes 0..3 (byte 0 lowest)
    mutable macHi: int           // MAC bytes 4..5
    mutable txRing: int64        // ring handles (addresses)
    mutable rxRing: int64
    mutable ctlRing: int64
    mutable evtRing: int64
    mutable rxQueues: int        // appended fields: readers check the message length
}
let ndRegisterBytes = 64

[<Struct; RawOverlay>]
type NdLinkMsg = {
    mutable up: int
    mutable mbps: int
}
let ndLinkBytes = 8

[<Struct; RawOverlay>]
type NdStatsMsg = {
    mutable rxFrames: int
    mutable txFrames: int
    mutable rxDrops: int
    mutable txDrops: int
    mutable irqs: int
    mutable lost: int      // interrupts the driver's watchdog found missing
    mutable tsoSegs: int   // appended: segments produced by TSO
    mutable rxHashed: int  // frames delivered with an RSS hash
    mutable rxCsumOk: int  // frames delivered with the L4 checksum verified
    mutable features: int  // cap bits in effect (-1 = driver doesn't say)
}
let ndStatsBytes = 40

// control words (stack -> driver, on the CTL ring): (op <<< 24) ||| arg
let ndCtlMcAdd = 1           // arg = 12-bit multicast hash (top bits of the CRC)
let ndCtlPromisc = 2         // arg = 0 off / 1 on
let ndCtlMtu = 3             // arg = MTU
let ndCtlStats = 4           // ask for a STATS message
let ndCtlUnregAck = 5        // UNREGISTER done: the stack never touches the 4 rings again
let ndCtlFeatures = 6        // arg = enabled cap mask (like ethtool -K); driver answers STATS

// ---- buf helpers (pure: they touch only the buf) -----------------------------
let ndBufAlloc () =
    let h = bufAlloc ndBufBytes
    if h > 0 then
        bufWr32 h ndOffFlags 0
        bufWr32 h ndOffAux 0
        bufWr32 h ndOffHdrs 0
        bufSetLen h 0
    h
// Frame start as a KPtr (int32-clean); ndFrame (raw int) stays for callers
// not ported yet.
let ndFrameK (h: int) : KPtr = kAdd (bufAddrK (bufH h)) ndHeadroom
let ndFrame (h: int) = bufAddr h + ndHeadroom
let ndLen (h: int) = bufLen h
let ndSetLen (h: int) (n: int) = bufSetLen h n
let ndFlags (h: int) = bufRd32 h ndOffFlags
let ndSetFlags (h: int) (f: int) = bufWr32 h ndOffFlags f
let ndAux (h: int) = bufRd32 h ndOffAux
let ndSetAux (h: int) (v: int) = bufWr32 h ndOffAux v
let ndDevOf (h: int) = bufRd32 h ndOffDev
let ndSetDev (h: int) (nd: int) = bufWr32 h ndOffDev nd
let ndL3Off (h: int) = bufRd32 h ndOffHdrs &&& 0xFF
let ndL4Off (h: int) = (bufRd32 h ndOffHdrs >>> 8) &&& 0xFF
let ndSetHdrs (h: int) (l3: int) (l4: int) = bufWr32 h ndOffHdrs (l3 ||| (l4 <<< 8))
let ndIsMsg (h: int) = if ndFlags h &&& ndfMsg <> 0 then 1 else 0

// Free slots on a ring (reads ring memory only).
// (Rings stay int handles until M6; their memory is read through a KPtr.)
let ndRingSpace (rb: int) =
    let r = kptrOf (int64 rb)
    let head = kRd32 r 0
    let tail = kRd32 r 4
    let cap = kRd32 r 8
    (tail - head - 1 + cap) &&& (cap - 1)

// ---- boot: the registration ring ---------------------------------------------
// Written once by ndInit (kernel init, before any proc is spawned).
let mutable ndRegRing = 0
let mutable ndRegLock = kptrNull

let ndInit () =
    if ndRegRing = 0 then
        ndRegRing <- ringCreate 16
        ndRegLock <- pageAllocContiguousK 1
        if ndRegLock <> kptrNull then kWr64 ndRegLock 0 0L

// ============================================================================
// Driver side.  Called only from a driver proc; touches only that driver's
// rings, the bufs it sends, and ndRegRing (multi-producer: under ndRegLock).
// ============================================================================
let ndMsgAlloc (kind: int) (bytes: int) =
    let h = ndBufAlloc ()
    if h > 0 then
        ndSetFlags h ndfMsg
        ndSetAux h kind
        kZero (ndFrameK h) bytes
        ndSetLen h bytes
    h

// Announce a device (NETDEV_REGISTER) with rxQueues HW RX queues.  1 = sent.
let ndDrvRegisterQ (kind: int) (caps: int) (mtu: int) (bdf: int) (macLo: int) (macHi: int)
                   (txRing: int) (rxRing: int) (ctlRing: int) (evtRing: int) (rxQueues: int) =
    let h = ndMsgAlloc ndMsgRegister ndRegisterBytes
    if h <= 0 then 0
    else
        let mutable m = kStruct<NdRegisterMsg> (ndFrameK h)
        m.kind <- kind
        m.caps <- caps
        m.mtu <- mtu
        m.bdf <- bdf
        m.macLo <- macLo
        m.macHi <- macHi
        m.txRing <- int64 txRing
        m.rxRing <- int64 rxRing
        m.ctlRing <- int64 ctlRing
        m.evtRing <- int64 evtRing
        m.rxQueues <- rxQueues
        spinLock (kRaw ndRegLock)
        let ok = ringTryWriteWake ndRegRing h
        spinUnlock (kRaw ndRegLock)
        if ok = 0 then bufRelease h
        ok

let ndDrvRegister (kind: int) (caps: int) (mtu: int) (bdf: int) (macLo: int) (macHi: int)
                  (txRing: int) (rxRing: int) (ctlRing: int) (evtRing: int) =
    ndDrvRegisterQ kind caps mtu bdf macLo macHi txRing rxRing ctlRing evtRing 1

// Link state change: a LINK message on the device's EVT ring.  1 = sent.
let ndDrvLink (evtRing: int) (up: int) (mbps: int) =
    let h = ndMsgAlloc ndMsgLink ndLinkBytes
    if h <= 0 then 0
    else
        let mutable m = kStruct<NdLinkMsg> (ndFrameK h)
        m.up <- up
        m.mbps <- mbps
        let ok = ringTryWriteWake evtRing h
        if ok = 0 then bufRelease h
        ok

let ndDrvStatsX (evtRing: int) (rxFrames: int) (txFrames: int) (rxDrops: int) (txDrops: int) (irqs: int) (lost: int)
                (tsoSegs: int) (rxHashed: int) (rxCsumOk: int) (features: int) =
    let h = ndMsgAlloc ndMsgStats ndStatsBytes
    if h <= 0 then 0
    else
        let mutable m = kStruct<NdStatsMsg> (ndFrameK h)
        m.rxFrames <- rxFrames
        m.txFrames <- txFrames
        m.rxDrops <- rxDrops
        m.txDrops <- txDrops
        m.irqs <- irqs
        m.lost <- lost
        m.tsoSegs <- tsoSegs
        m.rxHashed <- rxHashed
        m.rxCsumOk <- rxCsumOk
        m.features <- features
        let ok = ringTryWriteWake evtRing h
        if ok = 0 then bufRelease h
        ok

let ndDrvStats (evtRing: int) (rxFrames: int) (txFrames: int) (rxDrops: int) (txDrops: int) (irqs: int) (lost: int) =
    ndDrvStatsX evtRing rxFrames txFrames rxDrops txDrops irqs lost 0 0 0 -1

// A received frame (flags/aux already set).  1 = queued; 0 = ring full, the
// frame was released (the driver counts the drop).
let ndDrvDeliver (rxRing: int) (h: int) =
    if ringTryWriteWake rxRing h = 1 then 1
    else
        bufRelease h
        0

// Remove the device (NETDEV_UNREGISTER): the driver's last message on EVT;
// after it the driver writes none of its rings.  The stack drains RX/EVT,
// forgets the device and answers ndCtlUnregAck on CTL; only then may the
// driver free the 4 rings (and the bufs still on TX/CTL).  1 = sent.
let ndDrvUnregister (evtRing: int) =
    let h = ndMsgAlloc ndMsgUnregister 0
    if h <= 0 then 0
    else
        let ok = ringTryWriteWake evtRing h
        if ok = 0 then bufRelease h
        ok

// Driver side: wait (ms) for the ack on CTL; other control words and TX
// frames still arriving are released.  1 = acked.
let ndDrvAwaitUnregAck (ctlRing: int) (txRing: int) (ms: int) =
    let tpu = if tscPerUs > 0 then tscPerUs else 1000
    let deadline = int64 (cpuRdtsc ()) + int64 ms * 1000L * int64 tpu
    let mutable acked = 0
    while acked = 0 && int64 (cpuRdtsc ()) < deadline do
        let w = syncUs (Recv ctlRing) 1000
        if w > 0 && (w >>> 24) = ndCtlUnregAck then acked <- 1
        let mutable more = 1
        while more = 1 do
            let t = ringTryRead txRing
            if t > 0 then bufRelease t else more <- 0
    acked

// Free a ring made by ringCreate (its pages); bufs still on it are released
// when release = 1 (TX/RX/EVT carry bufs, CTL carries plain words).
let ndRingFree (rb: int) (release: int) =
    if rb <> 0 then
        if release = 1 then
            let mutable more = 1
            while more = 1 do
                let x = ringTryRead rb
                if x > 0 then bufRelease x else more <- 0
        let r = kptrOf (int64 rb)
        let cap = kRd32 r 8
        let pages = ((16 + cap * 4) + 4095) / 4096
        let mutable i = 0
        while i < pages do
            pageFree (kRaw (kAdd r (i * 4096)))
            i <- i + 1

// After ndDrvAwaitUnregAck: give the 4 rings back
let ndDrvFreeRings (txRing: int) (rxRing: int) (ctlRing: int) (evtRing: int) =
    ndRingFree txRing 1
    ndRingFree rxRing 1
    ndRingFree ctlRing 0
    ndRingFree evtRing 1

// ---- software fallbacks (pure) ------------------------------------------------
let ndSum16K (p: KPtr) (n: int) =
    let mutable s = 0
    let mutable i = 0
    while i + 1 < n do
        s <- s + ((kRd8 p i <<< 8) ||| kRd8 p (i + 1))
        i <- i + 2
    if i < n then s <- s + (kRd8 p i <<< 8)
    s
// raw-address form for callers not ported yet
let ndSum16 (p: int) (n: int) = ndSum16K (kptrOf (int64 p)) n
let ndFold (s0: int) =
    let mutable s = s0
    while s > 0xFFFF do s <- (s &&& 0xFFFF) + (s >>> 16)
    s

// Complete ndfTxIpCsum / ndfTxL4Csum in software (IPv4).  Clears the flags.
let ndSwCsum (h: int) =
    let f = ndFlags h
    let fr = ndFrameK h
    let n = ndLen h
    if f &&& (ndfTxIpCsum ||| ndfTxL4Csum) <> 0 && n >= 34 then
        let l3 = 14
        let ihl = (kRd8 fr l3 &&& 15) * 4
        if f &&& ndfTxIpCsum <> 0 then
            kWr16 fr (l3 + 10) 0
            let c = (~~~(ndFold (ndSum16K (kAdd fr l3) ihl))) &&& 0xFFFF
            kWr8 fr (l3 + 10) (c >>> 8)
            kWr8 fr (l3 + 11) (c &&& 0xFF)
        if f &&& ndfTxL4Csum <> 0 then
            let proto = kRd8 fr (l3 + 9)
            let l4 = l3 + ihl
            let ck = if proto = 6 then l4 + 16 else l4 + 6
            // the field holds the pseudo-header sum: sum over the segment
            let c0 = (~~~(ndFold (ndSum16K (kAdd fr l4) (n - l4)))) &&& 0xFFFF
            let c = if proto = 17 && c0 = 0 then 0xFFFF else c0
            kWr8 fr ck (c >>> 8)
            kWr8 fr (ck + 1) (c &&& 0xFF)
        ndSetFlags h (f &&& ~~~(ndfTxIpCsum ||| ndfTxL4Csum))

// ============================================================================
// Stack side.  Everything below is owned by the ONE stack proc (today the
// netdev test client; net.fs once it is ported).  No other proc reads or
// writes these tables.
// ============================================================================
let mutable ndCount = 0
let mutable ndEventGen = 0                         // bumps on every registration
let ndKind : int[] = Array.zeroCreate ndMax
let ndTx : int[] = Array.zeroCreate ndMax           // driver's rings (from REGISTER)
let ndRx : int[] = Array.zeroCreate ndMax
let ndCtl : int[] = Array.zeroCreate ndMax
let ndEvt : int[] = Array.zeroCreate ndMax
let ndCaps : int[] = Array.zeroCreate ndMax
let ndMtu : int[] = Array.zeroCreate ndMax
let ndBdf : int[] = Array.zeroCreate ndMax
let ndMacs : int[] = Array.zeroCreate (ndMax * 6)
let ndLinkUp : int[] = Array.zeroCreate ndMax
let ndLinkMbps : int[] = Array.zeroCreate ndMax
let ndLinkFlaps : int[] = Array.zeroCreate ndMax
let ndTxDrops : int[] = Array.zeroCreate ndMax      // stack-side drops (ring full / link down)
let ndRxDrops : int[] = Array.zeroCreate ndMax      // from the driver's STATS
let ndRxFrames : int[] = Array.zeroCreate ndMax
let ndTxFrames : int[] = Array.zeroCreate ndMax
let ndIrqs : int[] = Array.zeroCreate ndMax
let ndStatsGen : int[] = Array.zeroCreate ndMax
let ndLost : int[] = Array.zeroCreate ndMax
let ndRxQueues : int[] = Array.zeroCreate ndMax
let ndTsoSegs : int[] = Array.zeroCreate ndMax
let ndRxHashed : int[] = Array.zeroCreate ndMax
let ndRxCsumOk : int[] = Array.zeroCreate ndMax
let ndFeatures : int[] = Array.zeroCreate ndMax    // cap bits in effect (from STATS; caps until then)
let ndGone : int[] = Array.zeroCreate ndMax        // 1 = unregistered, slot reusable
let ndSlotGen : int[] = Array.zeroCreate ndMax     // bumps on (un)register of the slot
let ndLive (nd: int) = if nd >= 0 && nd < ndCount && ndGone.[nd] = 0 then 1 else 0

// per-device IPv4 config and the ARP cache (tables here; functions below)
let ndIp : int[] = Array.zeroCreate ndMax
let ndPrefix : int[] = Array.zeroCreate ndMax     // prefix length, 0 = unconfigured
let ndGw : int[] = Array.zeroCreate ndMax         // 0 = no gateway on this device
let ndDns : int[] = Array.zeroCreate ndMax
let ndConfigured : int[] = Array.zeroCreate ndMax // 1 static, 2 DHCP
let mutable ndDefault = -1                        // device holding the default route
let ndArpMax = 32
let ndArpIp : int[] = Array.zeroCreate ndArpMax
let ndArpMacHi : int[] = Array.zeroCreate ndArpMax   // bytes 0-1
let ndArpMacLo : int[] = Array.zeroCreate ndArpMax   // bytes 2-5
let ndArpDev : int[] = Array.zeroCreate ndArpMax
let mutable ndArpNext = 0

let ndMac (nd: int) (i: int) = ndMacs.[nd * 6 + i]

let ndPutMac (nd: int) =
    let mutable i = 0
    while i < 6 do
        putx8 (ndMac nd i)
        if i < 5 then putc 58
        i <- i + 1

// REGISTER -> a new nd
let ndStackOnRegister (h: int) =
    let mutable free = -1
    let mutable k = 0
    while k < ndCount do
        if free < 0 && ndGone.[k] = 1 then free <- k
        k <- k + 1
    if ndFlags h &&& ndfMsg <> 0 && ndAux h = ndMsgRegister && (free >= 0 || ndCount < ndMax) then
        let nd = if free >= 0 then free else ndCount
        let m = kStruct<NdRegisterMsg> (ndFrameK h)
        ndKind.[nd] <- m.kind
        ndCaps.[nd] <- m.caps
        ndMtu.[nd] <- m.mtu
        ndBdf.[nd] <- m.bdf
        let lo = m.macLo
        let hi = m.macHi
        let mutable i = 0
        while i < 4 do
            ndMacs.[nd * 6 + i] <- (lo >>> (8 * i)) &&& 0xFF
            i <- i + 1
        ndMacs.[nd * 6 + 4] <- hi &&& 0xFF
        ndMacs.[nd * 6 + 5] <- (hi >>> 8) &&& 0xFF
        ndRxQueues.[nd] <- if ndLen h >= 60 then m.rxQueues else 1
        ndFeatures.[nd] <- m.caps
        ndTx.[nd] <- int m.txRing
        ndRx.[nd] <- int m.rxRing
        ndCtl.[nd] <- int m.ctlRing
        ndEvt.[nd] <- int m.evtRing
        if nd = ndCount then ndCount <- nd + 1
        ndGone.[nd] <- 0
        ndLinkUp.[nd] <- 0
        ndLinkMbps.[nd] <- 0
        ndLinkFlaps.[nd] <- 0
        ndTxDrops.[nd] <- 0
        ndSlotGen.[nd] <- ndSlotGen.[nd] + 1
        ndEventGen <- ndEventGen + 1
        putS "[ND] register nd"
        putd nd
        putS " kind="
        putd ndKind.[nd]
        putS " mac "
        ndPutMac nd
        nl ()
    bufRelease h

let ndStackOnLink (nd: int) (h: int) =
    let m = kStruct<NdLinkMsg> (ndFrameK h)
    let up = m.up
    if up = 0 && ndLinkUp.[nd] = 1 then ndLinkFlaps.[nd] <- ndLinkFlaps.[nd] + 1
    ndLinkUp.[nd] <- up
    ndLinkMbps.[nd] <- m.mbps

let ndStackOnStats (nd: int) (h: int) =
    let m = kStruct<NdStatsMsg> (ndFrameK h)
    ndRxFrames.[nd] <- m.rxFrames
    ndTxFrames.[nd] <- m.txFrames
    ndRxDrops.[nd] <- m.rxDrops
    ndIrqs.[nd] <- m.irqs
    ndLost.[nd] <- m.lost
    if ndLen h >= 40 then
        ndTsoSegs.[nd] <- m.tsoSegs
        ndRxHashed.[nd] <- m.rxHashed
        ndRxCsumOk.[nd] <- m.rxCsumOk
        if m.features >= 0 then ndFeatures.[nd] <- m.features
    ndStatsGen.[nd] <- ndStatsGen.[nd] + 1

let ndDrainRelease (rb: int) =
    let mutable more = 1
    while more = 1 do
        let x = ringTryRead rb
        if x > 0 then bufRelease x else more <- 0

// UNREGISTER: drain what the driver left, forget the device, ack on CTL
let ndStackOnUnregister (nd: int) =
    ndDrainRelease ndRx.[nd]
    ndDrainRelease ndEvt.[nd]
    ndGone.[nd] <- 1
    ndLinkUp.[nd] <- 0
    ndConfigured.[nd] <- 0
    ndPrefix.[nd] <- 0
    ndIp.[nd] <- 0
    ndGw.[nd] <- 0
    let mutable i = 0
    while i < ndArpMax do
        if ndArpDev.[i] = nd then ndArpIp.[i] <- 0
        i <- i + 1
    if ndDefault = nd then
        ndDefault <- -1
        let mutable k = 0
        while k < ndCount do
            if ndDefault < 0 && ndGone.[k] = 0 && ndGw.[k] <> 0 then ndDefault <- k
            k <- k + 1
    ringTryWriteWake ndCtl.[nd] (ndCtlUnregAck <<< 24) |> ignore
    ndTx.[nd] <- 0
    ndRx.[nd] <- 0
    ndCtl.[nd] <- 0
    ndEvt.[nd] <- 0
    ndSlotGen.[nd] <- ndSlotGen.[nd] + 1
    ndEventGen <- ndEventGen + 1
    putS "[ND] unregister nd"
    putd nd
    nl ()

// One message from device nd's EVT ring.  Always 0 (handled).
let ndStackEvt (nd: int) (h: int) =
    if h > 0 then
        let unreg = if ndFlags h &&& ndfMsg <> 0 && ndAux h = ndMsgUnregister then 1 else 0
        if ndFlags h &&& ndfMsg <> 0 then
            if ndAux h = ndMsgLink then ndStackOnLink nd h
            if ndAux h = ndMsgStats then ndStackOnStats nd h
        bufRelease h
        if unreg = 1 && ndGone.[nd] = 0 then ndStackOnUnregister nd
    0

// One frame from device nd's RX ring: nd stamped, returned.
let ndStackRx (nd: int) (h: int) =
    if h <= 0 then 0
    else
        ndSetDev h nd
        h

// Non-blocking: registrations first, then one frame from any device.
// Returns a frame handle or 0.
let mutable ndRxNext = 0

// Drain device nd's EVT ring, then take one frame from its RX ring
let ndStackRxOne (nd: int) =
    let mutable go = ndLive nd
    while go = 1 do
        let e = ringTryRead ndEvt.[nd]
        if e > 0 then ndStackEvt nd e |> ignore else go <- 0
        if ndGone.[nd] = 1 then go <- 0
    if ndLive nd = 0 then 0
    else
        let h = ringTryRead ndRx.[nd]
        if h > 0 then ndStackRx nd h else 0

let ndStackPoll () =
    let mutable go = 1
    while go = 1 do
        let h = ringTryRead ndRegRing
        if h > 0 then ndStackOnRegister h else go <- 0
    let mutable r = 0
    let mutable k = 0
    while r = 0 && k < ndCount do
        let nd = (ndRxNext + k) % ndCount
        r <- ndStackRxOne nd
        k <- k + 1
    if ndCount > 0 then ndRxNext <- (ndRxNext + 1) % ndCount
    r

// The stack's blocking wait: registration ring + every EVT and RX ring.
// Wrapped so the result is a frame handle (nd stamped), 0 (registration /
// event handled) or NOT_READY on timeout.  Rebuild when ndEventGen changes.
// Wrap functions must be PURE (tag the value only): syncBlock re-runs the
// event's Wraps while holding schedLock, so a Wrap that wakes a proc (any
// ringTryWriteWake) deadlocks the CPU on schedLock.  Handlers run after sync.
let ndTagReg = 1
let ndTagEvt = 2
let ndTagRx = 3
// sync returns a 32-bit int: a Wrap returns (kind <<< 8) ||| idx and stashes
// its value (a buf handle, ctl word, ...) in ndTagVal; read it with ndTagV
// after sync.  kind < 16, idx < 256 (one slot per kind and idx).
let ndTagVal : int[] = Array.zeroCreate 4096
let ndTag (kind: int) (idx: int) (v: int) =
    let t = (kind <<< 8) ||| idx
    ndTagVal.[t] <- v
    t
let ndTagKind (r: int) = (r >>> 8) &&& 0xF
let ndTagIdx (r: int) = r &&& 0xFF
let ndTagV (r: int) = ndTagVal.[r &&& 0xFFF]
let ndStackEvent () =
    let mutable e = Wrap(Recv ndRegRing, fun h -> ndTag ndTagReg 0 h)
    let mutable nd = 0
    while nd < ndCount do
        let k = nd
        if ndGone.[k] = 0 then
            e <- Choose(Wrap(Recv ndEvt.[k], fun h -> ndTag ndTagEvt k h), Choose(Wrap(Recv ndRx.[k], fun h -> ndTag ndTagRx k h), e))
        nd <- nd + 1
    e

// Handle a value from ndStackEvent's sync (outside the scheduler lock):
// a frame handle (nd stamped) or 0.  Other tags are returned for the caller.
let ndStackDispatch (r: int) =
    let kind = ndTagKind r
    let idx = ndTagIdx r
    let v = ndTagV r
    if kind = ndTagReg then
        ndStackOnRegister v
        0
    elif kind = ndTagEvt then ndStackEvt idx v
    elif kind = ndTagRx then ndStackRx idx v
    else r

// Queue a frame for transmission on nd.  1 = queued; 0 = dropped (released).
let ndSend (nd: int) (h: int) =
    ndSetDev h nd
    if ndLive nd = 0 || ndLinkUp.[nd] = 0 then
        ndTxDrops.[nd] <- ndTxDrops.[nd] + 1
        bufRelease h
        0
    elif ringTryWriteWake ndTx.[nd] h = 0 then
        ndTxDrops.[nd] <- ndTxDrops.[nd] + 1
        bufRelease h
        0
    else 1

// Back-pressure: free slots on nd's TX ring.
let ndTxSpace (nd: int) = ndRingSpace ndTx.[nd]

// Filter / MTU / stats request to the driver.
let ndControl (nd: int) (op: int) (arg: int) =
    if ndLive nd = 0 then 0
    else ringTryWriteWake ndCtl.[nd] ((op <<< 24) ||| (arg &&& 0xFFFFFF))

// ---- per-device IPv4 configuration and routing (replaces net.fs's
// myIp*/gwIp*/gwMac* globals).  a.b.c.d packed as (a<<<24)|(b<<<16)|(c<<<8)|d.

let ndMaskOf (prefix: int) =
    // the top prefix bits of a 32-bit word (compared only with &&& and =)
    if prefix = 0 then 0 else -1 <<< (32 - prefix)

let ndSetAddr (nd: int) (ip: int) (prefix: int) (gw: int) (how: int) =
    ndIp.[nd] <- ip
    ndPrefix.[nd] <- prefix
    ndGw.[nd] <- gw
    ndConfigured.[nd] <- how
    if gw <> 0 && (ndDefault < 0 || ndLinkUp.[ndDefault] = 0) then ndDefault <- nd

// On-link device first (longest prefix), else the default route.
// Result: the nd, or -1 when unreachable; the next-hop IP is left in
// ndRouteHop (a packed result would not fit 32 bits).
let mutable ndRouteHop = 0
let ndRoute (dst: int) =
    let mutable best = -1
    let mutable bestLen = -1
    let mutable nd = 0
    while nd < ndCount do
        let p = ndPrefix.[nd]
        if ndConfigured.[nd] <> 0 && ndGone.[nd] = 0 && ndLinkUp.[nd] = 1 && p > bestLen then
            let m = ndMaskOf p
            if (dst &&& m) = (ndIp.[nd] &&& m) then
                best <- nd
                bestLen <- p
        nd <- nd + 1
    if best >= 0 then
        ndRouteHop <- dst
        best
    elif ndDefault >= 0 && ndLinkUp.[ndDefault] = 1 then
        ndRouteHop <- ndGw.[ndDefault]
        ndDefault
    else -1

// Is ip one of ours?  -> nd or -1.
let ndOwner (ip: int) =
    let mutable r = -1
    let mutable nd = 0
    while nd < ndCount do
        if r < 0 && ndConfigured.[nd] <> 0 && ndIp.[nd] = ip then r <- nd
        nd <- nd + 1
    r

// ARP cache, entries tagged with the device.

let ndArpFind (nd: int) (ip: int) =
    let mutable r = -1
    let mutable i = 0
    while i < ndArpMax do
        if r < 0 && ndArpIp.[i] = ip && ip <> 0 && ndArpDev.[i] = nd then r <- i
        i <- i + 1
    r

let ndArpLearn (nd: int) (ip: int) (hi: int) (lo: int) =
    let i0 = ndArpFind nd ip
    let mutable i = i0
    if i < 0 then
        i <- ndArpNext
        ndArpNext <- (ndArpNext + 1) % ndArpMax
    ndArpIp.[i] <- ip
    ndArpMacHi.[i] <- hi
    ndArpMacLo.[i] <- lo
    ndArpDev.[i] <- nd
