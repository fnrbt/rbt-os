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
//   * A driver announces each device on its explicitly wired registration
//     endpoint, carrying four queues: TX (stack -> driver frames), RX
//     (driver -> stack frames), CTL (stack -> driver control words) and EVT
//     (driver -> stack LINK / STATS messages).
//   * Message payloads are typed memory overlays of scalars and ring/buf
//     handles at ndFrameK.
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
//   +20  frame offset (0 => default ndHeadroom=128; else explicit byte offset)
//   +24  data offset  (0 => default ndHeadroom+netMsgData=256; else explicit payload offset)
//   +116 driver header area (virtio-net: 12 bytes, right before +128)
//   +128 frame (Ethernet header first) or message payload; bufLen = its length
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
// The stack subscribes to each registration, RX and EVT lane until detach.
// ============================================================================

let ndMax = 8

// ---- buf layout -------------------------------------------------------------
let ndOffFlags = 0
let ndOffAux = 4
let ndOffDev = 8
let ndOffHdrs = 12
let ndOffHash = 16
let ndOffFrame = 20          // 0 => default ndHeadroom (128); else explicit frame/NetMsg byte offset
let ndOffData = 24           // 0 => default ndHeadroom + netMsgData (256); else explicit payload byte offset
let ndOffDrv = 116           // 12-byte virtio-net header area immediately before ndHeadroom
let ndHeadroom = 128         // matches netMsgData = 128 for 0-copy wired NIC <-> netsvc <-> TCP RX & TX
let ndBufBytes = 2048 + ndHeadroom      // one standard frame (1518 + VLAN) per buf (fits in 1 x 4 KiB page)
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
let ndKindE1000 = 6
let ndKindTg3 = 7            // Broadcom BCM57766/BCM57765/BCM57762 Gigabit Ethernet

// message kinds (aux of a ndfMsg buf)
let ndMsgRegister = 1        // on the wired device registration endpoint
let ndMsgLink = 2            // on the device's EVT ring
let ndMsgStats = 3           // on the device's EVT ring
let ndMsgUnregister = 4      // on the device's EVT ring, the driver's last message
// Message payloads (at ndFrameK of a ndfMsg buf)
[<Struct; RawOverlay>]
type NdRegisterMsg = {
    mutable kind: int            // ndKind*
    mutable caps: int            // ndCap*
    mutable mtu: int
    mutable bdf: int             // bus << 8 | dev << 3 | fn
    mutable macLo: int           // MAC bytes 0..3 (byte 0 lowest)
    mutable macHi: int           // MAC bytes 4..5
    mutable txRing: int64        // 32-bit ring handles in the existing 64-bit wire slots
    mutable rxRing: int64
    mutable ctlRing: int64
    mutable evtRing: int64
    mutable rxQueues: int        // appended fields: readers check the message length
    mutable reportResult: int    // dynamic registration: request ndCtlRegResult
}
let private ndRegisterBytes = 64<bytes>

[<Struct; RawOverlay>]
type NdLinkMsg = {
    mutable up: int
    mutable mbps: int
}
let private ndLinkBytes = 8<bytes>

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
let private ndStatsBytes = 40<bytes>

// control words (stack -> driver, on the CTL ring): (op <<< 24) ||| arg
let ndCtlMcAdd = 1           // arg = 12-bit multicast hash (top bits of the CRC)
let ndCtlPromisc = 2         // arg = 0 off / 1 on
let ndCtlMtu = 3             // arg = MTU
let ndCtlStats = 4           // ask for a STATS message
let ndCtlUnregAck = 5        // UNREGISTER done: the stack never touches the 4 rings again
let ndCtlFeatures = 6        // arg = enabled cap mask (like ethtool -K); driver answers STATS
let ndCtlRegResult = 7       // arg = 1 accepted / 0 rejected; dynamic drivers wait before sending

// ---- buf helpers (pure: they touch only the buf) -----------------------------
let ndBufAlloc () =
    let h = bufAlloc ndBufBytes
    if h > 0 then
        bufWr32 h ndOffFlags 0
        bufWr32 h ndOffAux 0
        bufWr32 h ndOffHdrs 0
        bufWr32 h ndOffFrame 0
        bufWr32 h ndOffData 0
        bufSetLen h 0
    h
let ndFrameOff (h: int) =
    let o = bufRd32 h ndOffFrame
    if o > 0 then o else ndHeadroom
let ndSetFrameOff (h: int) (off: int) = bufWr32 h ndOffFrame off
let ndDataOff (h: int) = bufRd32 h ndOffData
let ndSetDataOff (h: int) (off: int) = bufWr32 h ndOffData off
let ndFrameK (h: int) : KPtr = kAdd (bufAddrPtr h) (ndFrameOff h * 1<bytes>)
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

// Free slots on a ring.
let ndRingSpace (rb: int) =
    let cap = ringCapacity rb
    if cap = 0 then 0 else cap - 1 - ringUsed rb

// A registration endpoint describes one driver class. VM subnet numbers are
// assigned by the composer, not advertised by the sender or picked by arrival
// order. A physical driver may register several devices of its class.
type NdVmDriver = { tx: RecvEndpoint; rx: SendEndpoint; ctl: RecvEndpoint; evt: SendEndpoint }
type NdVmService = { tx: SendEndpoint; rx: RecvEndpoint; ctl: SendEndpoint; evt: RecvEndpoint }
type NdPort = private { send: SendEndpoint; subnet: int; device: NdVmDriver option }

[<Struct>]
type NdForward = { Address: int; Port: int; Dns: int }

type NdRouting =
    | NdLocal
    | NdForwardUplink
    | NdForwardGuest of NdForward

type NdRegistration = {
    receive: RecvEndpoint
    kind: int
    subnet: int
    device: NdVmService option
    routing: NdRouting
}

let ndNoPort = { send = 0L<sendendpoint>; subnet = -1; device = None }
let ndPortValid (port: NdPort) =
    int64 port.send <> 0L &&
    match port.device with
    | None -> true
    | Some d -> int64 d.tx <> 0L && int64 d.rx <> 0L && int64 d.ctl <> 0L && int64 d.evt <> 0L
// Composer cleanup for a port that has not been handed to a worker.
let ndClosePort (port: NdPort) =
    endpointCloseSend port.send |> ignore
    match port.device with
    | Some d ->
        endpointCloseRecv d.tx |> ignore
        endpointCloseSend d.rx |> ignore
        endpointCloseRecv d.ctl |> ignore
        endpointCloseSend d.evt |> ignore
    | None -> ()

let ndVmDevice (port: NdPort) = port.device
let ndVmSubnet (port: NdPort) = port.subnet
let ndGuestMacLo = 0x12005452
let ndGuestMacHi subnet = 0x34 ||| ((0x56 + subnet) <<< 8)
let ndVmHostMacLo = 0xFC005452
let ndVmHostMacHi subnet = (subnet + 1) <<< 8
let ndVmHostIp subnet = 0x0A006401 + (subnet <<< 8)

let ndPortCreate kind subnet =
    let struct (_, tx, rx) = endpointCreate 8
    struct ({ send = tx; subnet = subnet; device = None },
            { receive = rx; kind = kind; subnet = subnet; device = None; routing = NdLocal })

let private ndVmDataSlots = 128
let ndVmPortCreate subnet =
    let struct (port, registration) = ndPortCreate ndKindVmNet subnet
    let struct (_, toGuest, tx) = endpointCreate ndVmDataSlots
    let struct (_, rx, fromGuest) = endpointCreate ndVmDataSlots
    let struct (_, control, ctl) = endpointCreate 16
    let struct (_, evt, events) = endpointCreate 16
    let driver: NdVmDriver = { tx = tx; rx = rx; ctl = ctl; evt = evt }
    let service: NdVmService = { tx = toGuest; rx = fromGuest; ctl = control; evt = events }
    struct ({ port with device = Some driver }, { registration with device = Some service })

let ndMovePort (port: NdPort) identity keepTransfer =
    if not (ndPortValid port) then ndNoPort
    else
        let device =
            match port.device with
            | Some d ->
                let moved: NdVmDriver =
                    { tx = endpointMoveRecv d.tx identity keepTransfer
                      rx = endpointMoveSend d.rx identity keepTransfer
                      ctl = endpointMoveRecv d.ctl identity keepTransfer
                      evt = endpointMoveSend d.evt identity keepTransfer }
                Some moved
            | None -> None
        { port with send = endpointMoveSend port.send identity keepTransfer; device = device }

let ndMoveRegistration (port: NdRegistration) identity =
    let device =
        match port.device with
        | Some d ->
            let moved: NdVmService =
                { tx = endpointMoveSend d.tx identity false
                  rx = endpointMoveRecv d.rx identity false
                  ctl = endpointMoveSend d.ctl identity false
                  evt = endpointMoveRecv d.evt identity false }
            Some moved
        | None -> None
    { port with receive = endpointMoveRecv port.receive identity false; device = device }

let ndRegistrationValid (port: NdRegistration) =
    int64 port.receive <> 0L &&
    match port.device with
    | None -> true
    | Some d -> int64 d.tx <> 0L && int64 d.rx <> 0L && int64 d.ctl <> 0L && int64 d.evt <> 0L

let ndSpawn name heap stack port ([<HeapEntry>] entry: NdPort -> unit) =
    spawnWithEndpointWiring name 0 heap stack (fun child ->
        let moved = ndMovePort port child false
        if ndPortValid moved then Some moved else None) entry
    |> procIdentityPid

// The boot composer selects the hardware before binding the two service ports.
let ndSpawnRouted name port acpi device ([<HeapEntry>] entry: NdPort * AcpiClient option * 'Device -> unit) =
    match device with
    | None ->
        ndClosePort port
        match acpi with
        | Some (route: AcpiClient) ->
            endpointCloseSend route.Request |> ignore
            endpointCloseRecv route.Reply |> ignore
        | None -> ()
        0<pid>
    | Some hardware ->
        spawnWithEndpointWiring name 0 (heapSize 1048576L<bytes>) 0L<bytes> (fun child ->
            let nd = ndMovePort port child false
            match acpiBindClient acpi child with
            | Some routed when ndPortValid nd -> Some (nd, routed, hardware)
            | _ -> None) entry
        |> procIdentityPid

// Bind the buf grant to the same receiver checked at publication. If the
// channel closed or is full, its sender still owns the reference.
let ndSendBuf tx h =
    let reader = endpointReceiverForSend tx
    if reader <= 0 || bufShareTo h reader = 0 then 0
    elif endpointTrySendTo tx reader h = 1 then
        bufRelease h
        1
    else
        bufCancelGrant h reader
        0

// ============================================================================
// Driver side: a driver only operates on its own queues and its NETDEV port.
// ============================================================================
let private ndMsgAlloc (kind: int) (size: int<bytes>) =
    let h = ndBufAlloc ()
    if h > 0 then
        ndSetFlags h ndfMsg
        ndSetAux h kind
        if size > 0<bytes> then kZero (ndFrameK h) size
        ndSetLen h (int size)
    h

// Announce a device (NETDEV_REGISTER). 1 = sent, not necessarily accepted.
let private ndDrvRegisterImpl (port: NdPort) (kind: int) (caps: int) (mtu: int) (bdf: int) (macLo: int) (macHi: int)
                              (txRing: int) (rxRing: int) (ctlRing: int) (evtRing: int) (rxQueues: int) (reportResult: int) =
    let stackSerial = endpointReceiverForSend port.send
    if stackSerial <= 0 then 0
    else
        match port.device with
        | None ->
            // Legacy native NIC queues can be advertised only by their owner.
            ringSetReader txRing
            ringSetReader ctlRing
            ringSetReaderSerial rxRing stackSerial
            ringSetReaderSerial evtRing stackSerial
        | Some _ -> ()
        let h = ndMsgAlloc ndMsgRegister ndRegisterBytes
        if h <= 0 then 0
        else
            let mutable m = overlay<NdRegisterMsg> (ndFrameK h)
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
            m.reportResult <- reportResult
            let ok = ndSendBuf port.send h
            if ok = 0 then bufRelease h
            ok

let ndDrvRegisterQ port kind caps mtu bdf macLo macHi txRing rxRing ctlRing evtRing rxQueues =
    ndDrvRegisterImpl port kind caps mtu bdf macLo macHi txRing rxRing ctlRing evtRing rxQueues 0

let ndDrvRegister port kind caps mtu bdf macLo macHi txRing rxRing ctlRing evtRing =
    ndDrvRegisterQ port kind caps mtu bdf macLo macHi txRing rxRing ctlRing evtRing 1

// Dynamic driver: wait for ndCtlRegResult before writing RX or EVT. On
// rejection the stack never touches these rings again; free them directly.
let ndVmRegister port =
    ndDrvRegisterImpl port ndKindVmNet 0 1500 0 ndVmHostMacLo (ndVmHostMacHi (ndVmSubnet port)) 0 0 0 0 1 1

let private ndLinkMsg up mbps =
    let h = ndMsgAlloc ndMsgLink ndLinkBytes
    if h > 0 then
        let mutable m = overlay<NdLinkMsg> (ndFrameK h)
        m.up <- up
        m.mbps <- mbps
    h

let private ndPostLegacy evt h =
    if h <= 0 then 0
    elif ringSendBuf evt h = 1 then 1
    else
        bufRelease h
        0

let private ndPost evt h =
    if h <= 0 then 0
    elif ndSendBuf evt h = 1 then 1
    else
        bufRelease h
        0

// Link state change: a LINK message on the device's EVT queue. 1 = sent.
let ndDrvLink evtRing up mbps = ndPostLegacy evtRing (ndLinkMsg up mbps)
let ndLinkWait evt up mbps =
    if ndRingSpace evt = 0 then Some (RingWritable evt)
    else
        let epoch = bufGeneration ()
        let h = ndLinkMsg up mbps
        if h <= 0 then Some (BuffersChanged epoch)
        elif ndPostLegacy evt h = 1 then None
        // The grant was returned; don't wake on our own release.
        else Some (BuffersChanged (bufGeneration ()))

let ndVmLinkChange (device: NdVmDriver) up mbps = ndPost device.evt (ndLinkMsg up mbps)

let private ndStatsMsg rxFrames txFrames rxDrops txDrops irqs lost tsoSegs rxHashed rxCsumOk features =
    let h = ndMsgAlloc ndMsgStats ndStatsBytes
    if h > 0 then
        let mutable m = overlay<NdStatsMsg> (ndFrameK h)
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
    h

let ndDrvStatsX evtRing rxFrames txFrames rxDrops txDrops irqs lost tsoSegs rxHashed rxCsumOk features =
    ndPostLegacy evtRing (ndStatsMsg rxFrames txFrames rxDrops txDrops irqs lost tsoSegs rxHashed rxCsumOk features)

let ndVmStats (device: NdVmDriver) rxFrames txFrames rxDrops txDrops =
    ndPost device.evt (ndStatsMsg rxFrames txFrames rxDrops txDrops 0 0 0 0 0 -1)

let ndDrvStats (evtRing: int) (rxFrames: int) (txFrames: int) (rxDrops: int) (txDrops: int) (irqs: int) (lost: int) =
    ndDrvStatsX evtRing rxFrames txFrames rxDrops txDrops irqs lost 0 0 0 -1

// A received frame (flags/aux already set).  1 = queued; 0 = ring full, the
// frame was released (the driver counts the drop).
let ndDrvDeliver rxRing h = ndPostLegacy rxRing h
let ndVmDeliver (device: NdVmDriver) h = ndPost device.rx h

// Remove the device (NETDEV_UNREGISTER): the driver's last message on EVT;
// after it the driver writes none of its rings.  The stack drains RX/EVT,
// forgets the device and answers ndCtlUnregAck on CTL; only then may the
// driver free the 4 rings (and the bufs still on TX/CTL).  1 = sent.
let ndDrvUnregister evtRing = ndPostLegacy evtRing (ndMsgAlloc ndMsgUnregister 0<bytes>)
let ndVmUnregister (device: NdVmDriver) = ndPost device.evt (ndMsgAlloc ndMsgUnregister 0<bytes>)

let ndDrainEndpoint rx =
    let sender = endpointSenderForRecv rx
    let mutable h = 0
    let mutable n = 0
    while h >= 0 && n < ndVmDataSlots do
        h <- endpointTryRecv rx
        if h > 0 && bufTakeFrom h sender = 1 then bufRelease h
        n <- n + 1

let ndVmAwaitUnregAck (device: NdVmDriver) =
    let deadline = deadlineInMs 2000L<ms>
    let recv = Choose(endpointRecvEvent device.ctl, Wrap(endpointRecvEvent device.tx, fun h ->
        if h > 0 && bufTakeFrom h (endpointSenderForRecv device.tx) = 1 then bufRelease h
        if h = ENDPOINT_CLOSED then ENDPOINT_CLOSED else 0))
    let mutable w = 0
    while w >= 0 && (w >>> 24) <> ndCtlUnregAck && not (deadlinePassed deadline) do
        w <- syncUntil recv deadline
    // Once acknowledged no more frames can arrive.
    ndDrainEndpoint device.tx
    w > 0 && (w >>> 24) = ndCtlUnregAck

// Driver side: wait (ms) for the ack on CTL; other control words and TX
// frames still arriving are released.  1 = acked.
let ndDrvAwaitUnregAck (ctlRing: int) (txRing: int) (ms: int) =
    let deadline = deadlineInMs (int64 ms * 1L<ms>)
    let recv = Choose(Recv ctlRing, Wrap(Recv txRing, fun h ->
        if h > 0 && bufTake h = 1 then bufRelease h
        0))
    let mutable w = 0
    while w >= 0 && (w >>> 24) <> ndCtlUnregAck && not (deadlinePassed deadline) do
        w <- syncUntil recv deadline
    if w > 0 && (w >>> 24) = ndCtlUnregAck then
        for i = 1 to ringUsed txRing do
            let h = ringTryRead txRing
            if h > 0 && bufTake h = 1 then bufRelease h
        1
    else 0

// Free a ring made by ringCreate (its pages); bufs still on it are released
// when release = 1 (TX/RX/EVT carry bufs, CTL carries plain words).
let ndRingFree (rb: int) (release: int) =
    if rb <> 0 then
        if release = 1 then
            let mutable more = 1
            while more = 1 do
                let x = ringTryRead rb
                if x > 0 then
                    if bufTake x = 1 then bufRelease x
                else more <- 0
        ringFree rb

// After ndDrvAwaitUnregAck: give the 4 rings back
let ndDrvFreeRings (txRing: int) (rxRing: int) (ctlRing: int) (evtRing: int) =
    ndRingFree txRing 1
    ndRingFree rxRing 1
    ndRingFree ctlRing 0
    ndRingFree evtRing 1

// ---- software fallbacks (pure) ------------------------------------------------
let ndSum16K (p: KPtr) (n: int<bytes>) =
    let mutable s = 0
    let mutable i = 0<bytes>
    while i + 1<bytes> < n do
        s <- s + ((kRd8 p i <<< 8) ||| kRd8 p (i + 1<bytes>))
        i <- i + 2<bytes>
    if i < n then s <- s + (kRd8 p i <<< 8)
    s

let ndFold (s0: int) =
    let mutable s = s0
    while s > 0xFFFF do s <- (s &&& 0xFFFF) + (s >>> 16)
    s

// Complete ndfTxIpCsum / ndfTxL4Csum in software (IPv4).  Clears the flags.
let ndSwCsum (h: int) =
    let f = ndFlags h
    if f &&& (ndfTxIpCsum ||| ndfTxL4Csum) <> 0 then
        let n = ndLen h * 1<bytes>
        if n >= 34<bytes> then
            let ip = kAdd (ndFrameK h) 14<bytes>
            let ihl = (kRd8 ip 0<bytes> &&& 15) * 4<bytes>
            if f &&& ndfTxIpCsum <> 0 then
                kWr16 ip 10<bytes> 0
                let c = (~~~(ndFold (ndSum16K ip ihl))) &&& 0xFFFF
                kWr8 ip 10<bytes> (c >>> 8)
                kWr8 ip 11<bytes> (c &&& 0xFF)
            if f &&& ndfTxL4Csum <> 0 then
                let proto = kRd8 ip 9<bytes>
                let l4 = kAdd ip ihl
                let ck = if proto = 6 then 16<bytes> else 6<bytes>
                // the field holds the pseudo-header sum: sum over the segment
                let c0 = (~~~(ndFold (ndSum16K l4 (n - 14<bytes> - ihl)))) &&& 0xFFFF
                let c = if proto = 17 && c0 = 0 then 0xFFFF else c0
                kWr8 l4 ck (c >>> 8)
                kWr8 l4 (ck + 1<bytes>) (c &&& 0xFF)
            ndSetFlags h (f &&& ~~~(ndfTxIpCsum ||| ndfTxL4Csum))

// ============================================================================
// Stack side.  Everything below is owned by the ONE stack proc (today the
// netdev test client; net.fs once it is ported).  No other proc reads or
// writes these tables.
// ============================================================================
[<PerProc>]
let mutable ndCount = 0
// Only netsvc mutates these slots. Collapse changes within one dispatch
// batch, including detach/reuse, before publishing the final slot image.
[<PerProc>]
let mutable ndStatusDirty = 0
let ndStatusChanged nd = ndStatusDirty <- ndStatusDirty ||| (1 <<< nd)
[<PerProc>]
let ndKind : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndDriverSerial : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndSubnet : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndRouting : NdRouting[] = Array.create ndMax NdLocal
[<PerProc>]
let private ndVmPorts : NdVmService option[] = Array.create ndMax None
[<PerProc>]
let ndTx : int[] = Array.zeroCreate ndMax           // driver's rings (from REGISTER)
[<PerProc>]
let ndRx : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndCtl : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndEvt : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndCaps : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndMtu : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndBdf : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndMacs : int[] = Array.zeroCreate (ndMax * 6)
[<PerProc>]
let ndLinkUp : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndLinkMbps : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndLinkFlaps : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndTxDrops : int[] = Array.zeroCreate ndMax      // stack-side drops (ring full / link down)
[<PerProc>]
let ndRxDrops : int[] = Array.zeroCreate ndMax      // from the driver's STATS
[<PerProc>]
let ndRxFrames : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndTxFrames : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndIrqs : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndStatsGen : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndLost : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndRxQueues : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndTsoSegs : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndRxHashed : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndRxCsumOk : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndFeatures : int[] = Array.zeroCreate ndMax    // cap bits in effect (from STATS; caps until then)
[<PerProc>]
let ndGone : int[] = Array.zeroCreate ndMax        // 1 = unregistered, slot reusable
[<PerProc>]
let ndSlotGen : int[] = Array.zeroCreate ndMax     // bumps on (un)register of the slot
let ndLive (nd: int) = if nd >= 0 && nd < ndCount && ndGone.[nd] = 0 then 1 else 0

// per-device IPv4 config and the ARP cache (tables here; functions below)
[<PerProc>]
let ndIp : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndPrefix : int[] = Array.zeroCreate ndMax     // prefix length, 0 = unconfigured
[<PerProc>]
let ndGw : int[] = Array.zeroCreate ndMax         // 0 = no gateway on this device
[<PerProc>]
let ndDns : int[] = Array.zeroCreate ndMax
[<PerProc>]
let ndConfigured : int[] = Array.zeroCreate ndMax // 1 static, 2 DHCP
[<PerProc>]
let mutable ndDefault = -1                        // device holding the default route
let ndArpMax = 32
[<PerProc>]
let ndArpIp : int[] = Array.zeroCreate ndArpMax
[<PerProc>]
let ndArpMacHi : int[] = Array.zeroCreate ndArpMax // bytes 0-1
[<PerProc>]
let ndArpMacLo : int[] = Array.zeroCreate ndArpMax // bytes 2-5
[<PerProc>]
let ndArpDev : int[] = Array.zeroCreate ndArpMax
[<PerProc>]
let mutable ndArpNext = 0

let ndMac (nd: int) (i: int) = ndMacs.[nd * 6 + i]

let ndPutMac (nd: int) =
    let mutable i = 0
    while i < 6 do
        putx8 (ndMac nd i)
        if i < 5 then putc 58
        i <- i + 1

// REGISTER -> a new nd
let private ndStackRegister (port: NdRegistration) h (m: NdRegisterMsg) =
    let serial = endpointSenderForRecv port.receive
    let mutable free = -1
    let mutable k = 0
    let tx = int m.txRing
    let rx = int m.rxRing
    let ctl = int m.ctlRing
    let evt = int m.evtRing
    let mutable used = false
    while k < ndCount do
        if ndGone.[k] = 1 then
            if free < 0 then free <- k
        elif (ndSubnet.[k] >= 0 && ndSubnet.[k] = port.subnet) ||
             (tx <> 0 && ndDriverSerial.[k] = serial && (tx = ndTx.[k] || rx = ndRx.[k] ||
                                              ctl = ndCtl.[k] || evt = ndEvt.[k])) then used <- true
        k <- k + 1
    let queues =
        if serial <= 0 then false
        else
            match port.device with
            | Some d ->
                tx = 0 && rx = 0 && ctl = 0 && evt = 0 &&
                endpointReceiverForSend d.tx = serial && endpointReceiverForSend d.ctl = serial &&
                endpointSenderForRecv d.rx = serial && endpointSenderForRecv d.evt = serial
            | None ->
                tx <> rx && tx <> ctl && tx <> evt && rx <> ctl && rx <> evt && ctl <> evt &&
                ringOwnerSerial tx = serial && ringReaderSerial tx = serial &&
                ringOwnerSerial ctl = serial && ringReaderSerial ctl = serial &&
                ringOwnerSerial rx = serial && ringReaderSerial rx = bufMe () &&
                ringOwnerSerial evt = serial && ringReaderSerial evt = bufMe ()
    let register = queues && m.kind = port.kind
    let accepted = register && not used && (free >= 0 || ndCount < ndMax)
    let nd = if free >= 0 then free else ndCount
    if accepted then
        ndKind.[nd] <- m.kind
        ndDriverSerial.[nd] <- serial
        ndSubnet.[nd] <- port.subnet
        ndRouting.[nd] <- port.routing
        ndVmPorts.[nd] <- port.device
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
        ndStatusChanged nd
        putS "[ND] register nd"
        putd nd
        putS " kind="
        putd ndKind.[nd]
        putS " mac "
        ndPutMac nd
        nl ()
    let report = register && m.reportResult = 1
    bufRelease h
    if report then
        let reply = (ndCtlRegResult <<< 24) ||| (if accepted then 1 else 0)
        match port.device with
        | Some d -> endpointTrySend d.ctl reply |> ignore
        | None -> ringTryWriteWake ctl reply |> ignore
    if accepted then nd else -1

let ndStackOnRegister port h =
    let m = bufAtPtr h ndHeadroom (int ndRegisterBytes)
    if not (kIsNull m) && ndLen h = int ndRegisterBytes &&
       ndFlags h &&& ndfMsg <> 0 && ndAux h = ndMsgRegister then
        ndStackRegister port h (overlay<NdRegisterMsg> m)
    else
        bufRelease h
        -1

let ndStackOnLink (nd: int) (h: int) =
    let m = overlay<NdLinkMsg> (ndFrameK h)
    let up = m.up
    if up <> ndLinkUp.[nd] || m.mbps <> ndLinkMbps.[nd] then ndStatusChanged nd
    if up = 0 && ndLinkUp.[nd] = 1 then ndLinkFlaps.[nd] <- ndLinkFlaps.[nd] + 1
    ndLinkUp.[nd] <- up
    ndLinkMbps.[nd] <- m.mbps

let ndStackOnStats (nd: int) (h: int) =
    let m = overlay<NdStatsMsg> (ndFrameK h)
    ndRxFrames.[nd] <- m.rxFrames
    ndTxFrames.[nd] <- m.txFrames
    ndRxDrops.[nd] <- m.rxDrops
    ndIrqs.[nd] <- m.irqs
    ndLost.[nd] <- m.lost
    if ndLen h >= int ndStatsBytes then
        ndTsoSegs.[nd] <- m.tsoSegs
        ndRxHashed.[nd] <- m.rxHashed
        ndRxCsumOk.[nd] <- m.rxCsumOk
        if m.features >= 0 then ndFeatures.[nd] <- m.features
    ndStatsGen.[nd] <- ndStatsGen.[nd] + 1

let ndDrainRelease (rb: int) sender =
    for i = 1 to ringUsed rb do
        let x = ringTryRead rb
        if x > 0 && bufTakeFrom x sender = 1 then bufRelease x

let ndStackInput nd events =
    match ndVmPorts.[nd] with
    | Some d -> EndpointReadable (if events then d.evt else d.rx)
    | None -> RingReadable (if events then ndEvt.[nd] else ndRx.[nd])

let ndStackRead nd events =
    match ndVmPorts.[nd] with
    | Some d -> endpointTryRecv (if events then d.evt else d.rx)
    | None -> ringTryRead (if events then ndEvt.[nd] else ndRx.[nd])

let ndStackWritable nd =
    match ndVmPorts.[nd] with
    | Some d -> EndpointWritable(d.tx, 1)
    | None -> RingWritable ndTx.[nd]

let private ndStackCtlWrite nd value =
    match ndVmPorts.[nd] with
    | Some d -> endpointTrySend d.ctl value
    | None -> ringTryWriteWake ndCtl.[nd] value

// UNREGISTER: drain what the driver left, forget the device, ack on CTL.
let ndStackOnUnregister (nd: int) ack =
    match ndVmPorts.[nd] with
    | Some d ->
        endpointArmRecv d.rx false
        endpointArmRecv d.evt false
        ndDrainEndpoint d.rx
        ndDrainEndpoint d.evt
    | None ->
        // Disarm before the ACK releases the driver's ring storage.
        ringSetWaiterWord ndRx.[nd] 0
        ringSetWaiterWord ndEvt.[nd] 0
        ndDrainRelease ndRx.[nd] ndDriverSerial.[nd]
        ndDrainRelease ndEvt.[nd] ndDriverSerial.[nd]
        if not ack then
            // The driver exited without its normal detach. Its input grants
            // have been swept on retirement and no worker may use the queues.
            ringFree ndTx.[nd]
            ringFree ndRx.[nd]
            ringFree ndCtl.[nd]
            ringFree ndEvt.[nd]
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
    if ack then ndStackCtlWrite nd (ndCtlUnregAck <<< 24) |> ignore
    ndVmPorts.[nd] <- None
    ndRouting.[nd] <- NdLocal
    ndTx.[nd] <- 0
    ndRx.[nd] <- 0
    ndCtl.[nd] <- 0
    ndEvt.[nd] <- 0
    ndSlotGen.[nd] <- ndSlotGen.[nd] + 1
    ndStatusChanged nd
    putS "[ND] unregister nd"
    putd nd
    nl ()

// One message from device nd's EVT ring.
let ndStackEvt (nd: int) (h: int) =
    if h > 0 then
        let valid = not (kIsNull (bufAtPtr h 0 ndHeadroom)) && ndFlags h &&& ndfMsg <> 0
        let op = if valid then ndAux h else 0
        if op = ndMsgLink && ndLen h = int ndLinkBytes &&
           not (kIsNull (bufAtPtr h ndHeadroom (int ndLinkBytes))) then ndStackOnLink nd h
        if op = ndMsgStats && ndLen h = int ndStatsBytes &&
           not (kIsNull (bufAtPtr h ndHeadroom (int ndStatsBytes))) then ndStackOnStats nd h
        bufRelease h
        if op = ndMsgUnregister && ndGone.[nd] = 0 then ndStackOnUnregister nd true

// One frame from device nd's RX ring: nd stamped, returned.
let ndStackRx (nd: int) (h: int) =
    let n = ndLen h
    if n < 14 || n > ndBufBytes - ndHeadroom || kIsNull (bufAtPtr h 0 (ndHeadroom + n)) then
        bufRelease h
        0
    else
        ndSetDev h nd
        h

// Queue a frame for transmission on nd.  1 = queued; 0 = dropped (released).
let ndSend (nd: int) (h: int) =
    ndSetDev h nd
    if ndLive nd = 0 || ndLinkUp.[nd] = 0 then
        ndTxDrops.[nd] <- ndTxDrops.[nd] + 1
        bufRelease h
        0
    else
        let sent =
            match ndVmPorts.[nd] with
            | Some d -> ndSendBuf d.tx h
            | None -> ringSendBuf ndTx.[nd] h
        if sent = 0 then
            ndTxDrops.[nd] <- ndTxDrops.[nd] + 1
            bufRelease h
        sent

// Back-pressure: free slots on nd's TX queue.
let ndTxSpace (nd: int) =
    match ndVmPorts.[nd] with
    | Some d -> endpointSendRoom d.tx
    | None -> ndRingSpace ndTx.[nd]

// Filter / MTU / stats request. Reserve one slot for the final unregister
// acknowledgement; the stack is the sole writer on this control ring.
let ndControl (nd: int) (op: int) (arg: int) =
    if ndLive nd = 0 then 0
    else
        let room =
            match ndVmPorts.[nd] with
            | Some d -> endpointSendRoom d.ctl
            | None -> ndRingSpace ndCtl.[nd]
        if room < 2 then 0
        else ndStackCtlWrite nd ((op <<< 24) ||| (arg &&& 0xFFFFFF))

// ---- per-device IPv4 configuration and routing (replaces net.fs's
// myIp*/gwIp*/gwMac* globals).  a.b.c.d packed as (a<<<24)|(b<<<16)|(c<<<8)|d.

let ndMaskOf (prefix: int) =
    if prefix = 0 then 0 else int ((0xFFFFFFFFL <<< (32 - prefix)) &&& 0xFFFFFFFFL)

let ndSetAddr (nd: int) (ip: int) (prefix: int) (gw: int) (how: int) =
    ndIp.[nd] <- ip
    ndPrefix.[nd] <- prefix
    ndGw.[nd] <- gw
    ndConfigured.[nd] <- how
    ndStatusChanged nd
    if gw <> 0 && (ndDefault < 0 || ndLinkUp.[ndDefault] = 0) then ndDefault <- nd

// On-link device first (longest prefix), else the default route.
// Result: (nd <<< 32) ||| nextHopIp, or -1L when unreachable.
let ndRoute64 (dst: int) =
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
    if best >= 0 then (int64 best <<< 32) ||| u32ToI64 dst
    elif ndDefault >= 0 && ndLinkUp.[ndDefault] = 1 then (int64 ndDefault <<< 32) ||| u32ToI64 ndGw.[ndDefault]
    else -1L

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
