[<AutoOpen>]
module Wifi

// ============================================================================
// OS Wi-Fi class interface (track WF).  Chip-agnostic contract between:
//   * chip driver procs   (iwl.fs: Intel AX2xx, mt7922.fs: MediaTek MT7922)
//   * the 802.11 layer    (wlan.fs: scan cache, BSS selection, auth/assoc
//                          state machine, key install, power-save policy)
//   * the supplicant      (wpa.fs: WPA2-PSK 4-way, WPA3-SAE group 19, PMF)
//   * user API clients    (wifitest.fs, a shell, ...)
// Procs share only bound endpoints and ownership-transferred buffers. Every
// message is a buf: an 8-byte header (kind | size << 16 | hash << 32, hash 0
// until K's [<Message(kind)>] lands) then a [<Struct; RawOverlay>] body at +8, then a
// variable tail (frame / SSID / key bytes) at wfTail.  Kind range 0x0E00-
// 0x0EFF (docs/globals-design.md registry).  A handle written to a ring moves
// its reference to the reader, which releases it.
//
// Data frames never pass through here: each driver registers a netdev
// (netdev.fs, ndKindWifi) and exchanges 802.3 frames with the one network
// stack; it reports LINK up only once wlan says the port is authorized.
// EAPOL (0x888E) is diverted by the driver to wlan (WfRxEapol), and wlan to
// the supplicant.  Management frames are 802.11 both ways (WfRxMgmt /
// WfTxMgmt).  Both chips are soft-MAC with firmware offloads, so the hw-ops
// below are mac80211-shaped (see X2's notes, WIFI_CLASS_API): scan, join
// (channel + BSS context + AP station before auth), assoc state, keys, port,
// leave, power save.  Nothing here is shaped around one chip.
// ============================================================================

let wfTail = 128                 // variable data starts here in every message
let wfMaxTail = 2048

// ---------------------------------------------------------------- kinds
// wlan -> driver (cmd ring)
let wfkScan = 0x0E01
let wfkScanAbort = 0x0E02
let wfkJoin = 0x0E03
let wfkTxMgmt = 0x0E04
let wfkAssoc = 0x0E05
let wfkSetKey = 0x0E06
let wfkPort = 0x0E07
let wfkLeave = 0x0E08
let wfkPs = 0x0E09
let wfkTxEapol = 0x0E0A
let wfkRefreshRadio = 0x0E0B
// driver -> its station (on the wired event endpoint)
let wfkRegister = 0x0E40
let wfkDone = 0x0E41
let wfkRxMgmt = 0x0E42
let wfkRxEapol = 0x0E43
let wfkScanDone = 0x0E44
let wfkTxStatus = 0x0E45
let wfkBeaconLoss = 0x0E46
let wfkRfkill = 0x0E47
// wlan <-> supplicant
let wskStart = 0x0E80
let wskSaeRx = 0x0E81
let wskSaeTx = 0x0E82
let wskSaeDone = 0x0E83
let wskEapolRx = 0x0E84
let wskEapolTx = 0x0E85
let wskSetKey = 0x0E86
let wskDone = 0x0E87
let wskStop = 0x0E88
// user API (client <-> wlan)
let wukScan = 0x0EC1
let wukBss = 0x0EC2
let wukScanEnd = 0x0EC3
let wukConnect = 0x0EC4
let wukDisconnect = 0x0EC5
let wukStatus = 0x0EC6
let wukPs = 0x0EC7             // 0/1 while authorized; restore policy on reconnect
let wukEvent = 0x0EC8
let wukWatch = 0x0EC9          // subscribe to wukStatus changes on the bound reply endpoint

// chip kinds
let wfChipIwl = 1
let wfChipMt = 2
let wfChipRtw88 = 3
let wfChipBrcm = 4
// capability bits (WfRegister.caps)
let wfCapBand2 = 1
let wfCapBand5 = 2
let wfCapBand6 = 4
let wfCapPmf = 8
let wfCapHwCrypto = 16           // CCMP in hardware (both chips)
let wfCapFwBeaconLoss = 32       // firmware reports beacon loss
let wfCapPs = 64                 // firmware power save
let wfCapHe = 128                // HE SU, 20 MHz, one spatial stream
// bands (as 802.11 operating bands)
let wfBand2 = 0
let wfBand5 = 1
let wfBand6 = 2
// security (user API and BSS entries)
let wfSecOpen = 0
let wfSecWpa2 = 1
let wfSecWpa3 = 2
// cipher suites (WfSetKey.cipher): 802.11 suite types
let wfCipherCcmp = 4
let wfCipherBipCmac = 6
let wfCipherGcmp = 8
// key flags
let wfKeyPairwise = 1
let wfKeyGroup = 2
let wfKeyIgtk = 4
let wfKeyDel = 8
// connection states (wukStatus / wukEvent)
let wfStIdle = 0
let wfStScanning = 1
let wfStAuth = 2
let wfStAssoc = 3
let wfStHandshake = 4
let wfStConnected = 5
let wfStRfkill = 6

// ---------------------------------------------------------------- messages
// Bodies at +8 of the buf (structAt (wfBody h)).  Fields: scalars only.

[<Struct; RawOverlay>]
type WfRegister = {
    mutable chip: int
    mutable caps: int
    mutable macLo: int           // MAC bytes 0..3 (byte 0 lowest)
    mutable macHi: int           // bytes 4..5
    mutable rfkill: int          // 1 = hardware rfkill asserted at registration
}

// Scan: tail = SSID (directed probe) when ssidLen > 0
[<Struct; RawOverlay>]
type WfScan = {
    mutable cookie: int
    mutable bands: int           // wfCapBand* mask
    mutable passive: int
    mutable ssidLen: int
}

[<Struct; RawOverlay>]
type WfCookie = {
    mutable cookie: int
    mutable arg: int
}

// Join: before authentication.  The driver sets up the channel, the BSS
// (MAC/link) context and the AP station, and protects the session so the
// auth/assoc exchange can happen.
[<Struct; RawOverlay>]
type WfJoin = {
    mutable cookie: int
    mutable band: int
    mutable chan: int
    mutable beaconInt: int
    mutable bssidLo: int
    mutable bssidHi: int
    mutable dtim: int
    mutable mfp: int
}

// Management frame TX: tail = 802.11 frame (header + body, no FCS)
[<Struct; RawOverlay>]
type WfTxMgmt = {
    mutable cookie: int
    mutable len: int
    mutable noAck: int
    mutable protect: int         // 1 = robust frame to protect (PMF, needs keys)
}

[<Struct; RawOverlay>]
type WfAssoc = {
    mutable cookie: int
    mutable assoc: int           // 1 associated, 0 not
    mutable aid: int
    mutable qos: int             // 1: tail carries four WMM AC parameter records
    mutable dtim: int
    mutable beaconInt: int
    mutable mfp: int
    mutable he: int              // 0 or negotiated MCS, LDPC, BSS color and HE operation parameters
}

// Key install: tail = key bytes
[<Struct; RawOverlay>]
type WfSetKey = {
    mutable cookie: int
    mutable cipher: int
    mutable keyIdx: int
    mutable flags: int           // wfKey*
    mutable keyLen: int
    mutable pad0: int
    mutable rsc: int64           // receive sequence counter (group keys)
}

// Completion of any hw-op
[<Struct; RawOverlay>]
type WfDone = {
    mutable cookie: int
    mutable op: int              // kind of the request
    mutable status: int          // 0 ok
    mutable arg: int
}

// Received management frame: tail = 802.11 frame
[<Struct; RawOverlay>]
type WfRxMgmt = {
    mutable band: int
    mutable chan: int
    mutable rssi: int            // dBm
    mutable len: int
    mutable flags: int           // 1 = decrypted (robust mgmt)
    mutable pad0: int
    mutable tsf: int64
}

// EAPOL frame both ways: tail = 802.3 frame
[<Struct; RawOverlay>]
type WfEapol = {
    mutable cookie: int
    mutable len: int
}

[<Struct; RawOverlay>]
type WfEvent = {
    mutable code: int
    mutable arg: int
}

// supplicant start: tail = passphrase | SSID | AP RSNE | own RSNE (lengths below)
[<Struct; RawOverlay>]
type WsStart = {
    mutable attempt: int
    mutable akm: int             // 2 PSK, 8 SAE
    mutable mfp: int             // 0 off, 1 capable, 2 required
    mutable pwLen: int
    mutable ssidLen: int
    mutable apRsneLen: int
    mutable ownRsneLen: int
    mutable pad0: int
    mutable ownLo: int
    mutable ownHi: int
    mutable bssidLo: int
    mutable bssidHi: int
    mutable h2e: int             // 1 = use SAE hash-to-element
    mutable pad1: int
}

// supplicant frames (SAE auth bodies, EAPOL bodies): tail = data
[<Struct; RawOverlay>]
type WsData = {
    mutable attempt: int
    mutable len: int
    mutable status: int
    mutable seq: int             // SAE transaction / status
}

[<Struct; RawOverlay>]
type WsKey = {
    mutable attempt: int
    mutable cipher: int
    mutable keyIdx: int
    mutable flags: int
    mutable keyLen: int
    mutable pad0: int
    mutable rsc: int64
}

// user API request/reply: tail = SSID then passphrase (connect), SSID (BSS)
[<Struct; RawOverlay>]
type WuMsg = {
    mutable op: int
    mutable status: int
    mutable state: int
    mutable sec: int
    mutable ssidLen: int
    mutable pwLen: int
    mutable chan: int
    mutable band: int
    mutable rssi: int
    mutable bssidLo: int
    mutable bssidHi: int
    mutable arg: int
    mutable arg2: int
    mutable requestId: int       // scan id; watched status/events carry latest command epoch
    mutable surveyId: int        // wukStatus: active control peer scan, zero when retired
}

// ---------------------------------------------------------------- buf helpers
let wfMsgAlloc (kind: int) (tailBytes: int) =
    let h = if kind < 0 || kind > 0xFFFF || tailBytes < 0 || tailBytes > wfMaxTail then 0 else bufAlloc (wfTail + tailBytes)
    if h > 0 then
        let a = bufAddrPtr h
        if kIsNull a then
            bufRelease h
            0
        else
            kZero a (wfTail * 1<bytes>)
            kWr64 a 0<bytes> (int64 (kind ||| ((wfTail + tailBytes) <<< 16)))
            bufSetLen h (wfTail + tailBytes)
            h
    else 0
let wfKind (h: int) =
    if h > 0 then
        let len = bufLen h
        if len >= wfTail && len <= wfTail + wfMaxTail && bufIsContig h = 1 then
            let a = bufAddrPtr h
            if not (kIsNull a) && ((kRd64 a 0<bytes> >>> 16) &&& 0xFFFFL) = int64 len then
                int (kRd64 a 0<bytes>) &&& 0xFFFF
            else 0
        else 0
    else 0
let wfBody (h: int) : KPtr = kAdd (bufAddrPtr h) 8<bytes>
let wfTailAddr (h: int) : KPtr = kAdd (bufAddrPtr h) (wfTail * 1<bytes>)
let wfValid (h: int) =
    h > 0 &&
    let len = bufLen h
    len >= wfTail && len <= wfTail + wfMaxTail && bufIsContig h = 1 &&
    let a = bufAddrPtr h
    not (kIsNull a) && ((kRd64 a 0<bytes> >>> 16) &&& 0xFFFFL) = int64 len
let wfFits (h: int) (len: int) = h > 0 && len >= 0 && bufIsContig h = 1 && len <= bufLen h - wfTail

let wfIsSecretKind (k: int) =
    k = wskStart || k = wskSetKey || k = wfkSetKey || k = wukConnect

let wfZeroSecretTail (h: int) =
    if wfValid h && wfIsSecretKind (wfKind h) then
        kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)

// Consume the sender's buffer. First bind ownership to the live reader of
// this endpoint, then enqueue only if that exact reader is still attached.
let wfSend (tx: SendEndpoint) (h: int) =
    if h <= 0 then 0
    else
        let serial = endpointReceiverForSend tx
        if serial <= 0 || bufGiveTo h serial <> 1 then
            wfZeroSecretTail h
            bufRelease h
            0
        elif endpointTrySendTo tx serial h = 1 then 1
        else
            bufReclaim h serial
            if wfValid h then
                wfZeroSecretTail h
                bufRelease h
            0

let wfTake (rx: RecvEndpoint) (h: int) =
    if h <= 0 then false
    else
        let sender = endpointSenderForRecv rx
        sender > 0 && bufTakeFrom h sender = 1

// ---------------------------------------------------------------- bytes
let rd8 (a: KPtr) = kRd8 a 0<bytes>
let rd16le (a: KPtr) = kRd16 a 0<bytes>
let rd32le (a: KPtr) = kRd32 a 0<bytes>
let rd16be (a: KPtr) = (rd8 a <<< 8) ||| rd8 (kAdd a 1<bytes>)
let wr16be (a: KPtr) (v: int) =
    kWr8 a 0<bytes> ((v >>> 8) &&& 0xFF)
    kWr8 a 1<bytes> (v &&& 0xFF)
let wr16le (a: KPtr) (v: int) = kWr16 a 0<bytes> v
let wr32le (a: KPtr) (v: int) = kWr32 a 0<bytes> v
let bytesEq (a: KPtr) (b: KPtr) (n: int) =
    if n < 0 || (n > 0 && (kIsNull a || kIsNull b)) then 0
    else
        let mutable ok = 1
        let mutable i = 0
        while i < n && ok = 1 do
            if kRd8 a (i * 1<bytes>) <> kRd8 b (i * 1<bytes>) then ok <- 0
            i <- i + 1
        ok
let macLoAt (a: KPtr) = rd32le a
let macHiAt (a: KPtr) = rd16le (kAdd a 4<bytes>)
let macPut (a: KPtr) (lo: int) (hi: int) =
    if not (kIsNull a) then
        wr32le a lo
        wr16le (kAdd a 4<bytes>) hi
let putMac (lo: int) (hi: int) =
    let mutable i = 0
    while i < 6 do
        let b = if i < 4 then (lo >>> (8 * i)) &&& 0xFF else (hi >>> (8 * (i - 4))) &&& 0xFF
        putx8 b
        if i < 5 then putc 58
        i <- i + 1
let putBytesStr (a: KPtr) (n: int) =
    if not (kIsNull a) && n > 0 then
        let mutable i = 0
        while i < n do
            let c = kRd8 a (i * 1<bytes>)
            putc (if c >= 32 && c < 127 then c else 63)
            i <- i + 1

// 32-bit signal values are represented as signed ints.
let wfSx32 (v: int) = sx32 (int64 v)
// Yielding sleep (delayUs spins and starves the other native procs on -smp 1)
let wfSleepMs (ms: int) = syncUntil Never (deadlineInMs (int64 ms * 1L<ms>)) |> ignore

// Explicit hardware boot resource. Only the composer enumerates PCI or enables
// the function; drivers are given its mapped register window and IRQ wait slot.
type WfRadioResource = {
    Bar: MmioBase
    Irq: IrqWait
    Msi: bool
    mutable Intx: int
    Bdf: int
    DeviceId: int
}

type WfDriverPorts = {
    Radio: WfRadioResource
    Routing: AcpiClient option
    Commands: RecvEndpoint
    Events: SendEndpoint
    Firmware: FwPort
    Network: NdPort
}

let mutable private radioPci = -1
let wifiRadioPci () = radioPci

let wifiResourceBar (i: int) (barIdx: int) =
    let bus = pciBusOf i
    let dev = pciDevOf i
    let fn = pciFnOf i
    let b = bdfOf bus dev fn
    let bar = barMap (pciBarOf b barIdx)
    let irq = irqWaitAlloc ()
    pciIntxDisable b
    pciEnableMemoryBusMaster bus dev fn
    let msi = msiProgram b (irqWaitVector irq) bspLapicId
    radioPci <- int b
    { Bar = bar; Irq = irq; Msi = msi; Intx = -1; Bdf = int b; DeviceId = pciDeviceOf i }

let wifiResource (i: int) = wifiResourceBar i 0

// ACPI RPC must run in the driver proc. These radios use legacy causes
// with MSI or INTx, not the separate MSI-X cause/IVAR programming model.
let wfBindIrq (ports: WfDriverPorts) =
    let radio = ports.Radio
    if not radio.Msi then
        let b = radio.Bdf * 1<bdf>
        let route = pciIntxRoute ports.Routing b
        if route >= 0 && ioapicBindIntx route radio.Irq then
            radio.Intx <- route
            pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~0x400)
    acpiCloseClient ports.Routing
    if radio.Msi || radio.Intx >= 0 then true
    else
        putS "[WIFI] no MSI or routable INTx\n"
        fwClosePort ports.Firmware
        ndClosePort ports.Network
        irqWaitFree radio.Irq true |> ignore
        false

let wfRearm (radio: WfRadioResource) =
    if radio.Intx >= 0 then ioapicRearmIntx radio.Intx radio.Irq

let wfUnbind (radio: WfRadioResource) =
    if radio.Intx >= 0 then
        pciIntxDisable (radio.Bdf * 1<bdf>)
        ioapicUnbindIntx radio.Intx radio.Irq

let wfDrvRegister (events: SendEndpoint) (chip: int) (caps: int) (macLo: int) (macHi: int) (rfkill: int) =
    let mhi = macHi &&& 0xFFFF
    if (chip <> wfChipIwl && chip <> wfChipMt && chip <> wfChipRtw88 && chip <> wfChipBrcm) || (macLo = 0 && mhi = 0) || (macLo &&& 1) <> 0 then 0
    else
        let h = wfMsgAlloc wfkRegister 0
        if h <= 0 then 0
        else
            let mutable m = kStruct<WfRegister> (wfBody h)
            m.chip <- chip
            m.caps <- caps
            m.macLo <- macLo
            m.macHi <- mhi
            m.rfkill <- if rfkill <> 0 then 1 else 0
            wfSend events h

let wfDrvDone (evtRing: SendEndpoint) (cookie: int) (op: int) (status: int) (arg: int) =
    if op >= wfkScan && op <= wfkTxEapol then
        let h = wfMsgAlloc wfkDone 0
        if h > 0 then
            let mutable m = kStruct<WfDone> (wfBody h)
            m.cookie <- cookie
            m.op <- op
            m.status <- status
            m.arg <- arg
            wfSend evtRing h |> ignore

let wfDrvEvent (evtRing: SendEndpoint) (kind: int) (code: int) (arg: int) =
    if kind >= wfkRegister && kind <= wfkRfkill then
        let h = wfMsgAlloc kind 0
        if h > 0 then
            let mutable m = kStruct<WfEvent> (wfBody h)
            m.code <- code
            m.arg <- arg
            wfSend evtRing h |> ignore

// Retain state transitions across congestion. A release must never erase
// an unsent loss: the stack has to invalidate the lease and the station
// has to retire the old keys before either sees the link return.
type WfNotices = {
    mutable LinkDown: bool
    mutable LinkUp: bool
    mutable Blocked: bool
    mutable Released: bool
    mutable Lost: bool
}

let wfNotices () =
    { LinkDown = false; LinkUp = false; Blocked = false; Released = false; Lost = false }

let wfLinkChange (n: WfNotices) (up: int) =
    if up = 0 then n.LinkDown <- true
    n.LinkUp <- up <> 0

let wfRadioChange (n: WfNotices) (blocked: int) =
    if blocked <> 0 then
        n.Blocked <- true
        n.Lost <- false
    n.Released <- blocked = 0

let private wfNotifyStation (n: WfNotices) (tx: SendEndpoint) =
    let room = endpointSendRoom tx
    if room = ENDPOINT_CLOSED then
        n.Blocked <- false
        n.Released <- false
        n.Lost <- false
        None
    elif room = 0 then Some (EndpointWritable(tx, 1))
    else
        let epoch = bufGeneration ()
        let h = wfMsgAlloc (if n.Blocked || n.Released then wfkRfkill else wfkBeaconLoss) 0
        if h <= 0 then Some (BuffersChanged epoch)
        else
            let mutable m = kStruct<WfEvent> (wfBody h)
            m.code <- if n.Blocked then 1 else 0
            if wfSend tx h = 1 then
                if n.Blocked then n.Blocked <- false
                elif n.Released then n.Released <- false
                else n.Lost <- false
            else
                n.Blocked <- false
                n.Released <- false
                n.Lost <- false
            None

let wfNoticeEvent (n: WfNotices) (net: int) (tx: SendEndpoint) (attached: bool) (work: Event) =
    let mutable evt = work
    if n.LinkDown then
        match ndLinkWait net 0 0 with
        | Some wait -> evt <- Choose(Wrap(wait, fun _ -> 0), evt)
        | None -> n.LinkDown <- false
    if n.LinkUp && not n.LinkDown then
        match ndLinkWait net 1 1200 with
        | Some wait -> evt <- Choose(Wrap(wait, fun _ -> 0), evt)
        | None -> n.LinkUp <- false
    let mutable sending = attached
    while sending && (n.Blocked || n.Released || n.Lost) do
        match wfNotifyStation n tx with
        | Some wait ->
            evt <- Choose(Wrap(wait, fun _ -> 0), evt)
            sending <- false
        | None -> ()
    evt

// ---------------------------------------------------------------- 802.11 bits
let fcProbeReq = 0x40
let fcProbeResp = 0x50
let fcBeacon = 0x80
let fcAuth = 0xB0
let fcDeauth = 0xC0
let fcDisassoc = 0xA0
let fcAssocReq = 0x00
let fcAssocResp = 0x10
let fcReassocReq = 0x20
let fcReassocResp = 0x30
let fcAction = 0xD0
let ieSsid = 0
let ieRates = 1
let ieDs = 3
let ieTim = 5
let ieCountry = 7
let ieHtCap = 45
let ieRsn = 48
let ieExtRates = 50
let ieHtOper = 61
let ieRsnx = 244
let ieExt = 255

// Find IE id in [p, p+len): address of the element (id byte) or 0
let ieFind (p: KPtr) (len: int) (id: int) : KPtr =
    let mutable o = 0
    let mutable r = kptrNull
    while not (kIsNull p) && id >= 0 && id <= 255 && kIsNull r && o + 2 <= len do
        let l = kRd8 p ((o + 1) * 1<bytes>)
        if o + 2 + l > len then o <- len
        elif kRd8 p (o * 1<bytes>) = id then r <- kAdd p (o * 1<bytes>)
        else o <- o + 2 + l
    r

let llcSnapOk (p: KPtr) =
    if not (kIsNull p) && kRd8 p 0<bytes> = 0xAA && kRd8 p 1<bytes> = 0xAA && kRd8 p 2<bytes> = 3 && kRd8 p 3<bytes> = 0 && kRd8 p 4<bytes> = 0 && kRd8 p 5<bytes> = 0 then 1 else 0
