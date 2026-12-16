[<AutoOpen>]
module Wifi

// ============================================================================
// OS Wi-Fi class interface (track WF).  Chip-agnostic contract between:
//   * chip driver procs   (iwl.fs: Intel AX211, mt7922.fs: MediaTek MT7922)
//   * the 802.11 layer    (wlan.fs: scan cache, BSS selection, auth/assoc
//                          state machine, key install, power-save policy)
//   * the supplicant      (wpa.fs: WPA2-PSK 4-way, WPA3-SAE group 19, PMF)
//   * user API clients    (wifitest.fs, a shell, ...)
// Architecture rule: procs share nothing but rings and buf handles.  Every
// message is a buf: an 8-byte header (kind | size << 16 | hash << 32, hash 0
// until K's [<Message(kind)>] lands) then a [<Struct>] body at +8, then a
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

let wfMaxDev = 2
let wfTail = 128                 // variable data starts here in every message
let wfMsgBytes = 2048 + wfTail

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
// driver -> wlan (registration ring, then the device's evt ring)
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
let wukOpen = 0x0EC0
let wukScan = 0x0EC1
let wukBss = 0x0EC2
let wukScanEnd = 0x0EC3
let wukConnect = 0x0EC4
let wukDisconnect = 0x0EC5
let wukStatus = 0x0EC6
let wukPs = 0x0EC7
let wukEvent = 0x0EC8

// chip kinds
let wfChipIwl = 1
let wfChipMt = 2
// capability bits (WfRegister.caps)
let wfCapBand2 = 1
let wfCapBand5 = 2
let wfCapBand6 = 4
let wfCapPmf = 8
let wfCapHwCrypto = 16           // CCMP in hardware (both chips)
let wfCapFwBeaconLoss = 32       // firmware reports beacon loss
let wfCapPs = 64                 // firmware power save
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
// Bodies at +8 of the buf (kStruct (wfBodyK h)).  Fields: scalars only.

[<Struct; RawOverlay>]
type WfRegister = {
    mutable chip: int
    mutable caps: int
    mutable macLo: int           // MAC bytes 0..3 (byte 0 lowest)
    mutable macHi: int           // bytes 4..5
    mutable cmdRing: int64       // wlan -> driver
    mutable evtRing: int64       // driver -> wlan
    mutable rfkill: int          // 1 = hardware rfkill asserted at registration
    mutable bdf: int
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
    mutable qos: int
    mutable dtim: int
    mutable beaconInt: int
    mutable mfp: int
    mutable ht: int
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
    mutable dev: int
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
    mutable dev: int
    mutable len: int
    mutable status: int
    mutable seq: int             // SAE transaction / status
}

[<Struct; RawOverlay>]
type WsKey = {
    mutable dev: int
    mutable cipher: int
    mutable keyIdx: int
    mutable flags: int
    mutable keyLen: int
    mutable pad0: int
    mutable rsc: int64
}

// user API: open a session
[<Struct; RawOverlay>]
type WuOpen = {
    mutable reqRing: int64
    mutable respRing: int64
}

// user API request/reply: tail = SSID then passphrase (connect), SSID (BSS)
[<Struct; RawOverlay>]
type WuMsg = {
    mutable dev: int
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
}

// ---------------------------------------------------------------- buf helpers

// A WF message is a buf: 8-byte header {kind:16 | size:16}, body at +8, tail at +wfTail.
// Ring items and buf handles stay plain ints until M6 (RingH/MsgH).
let wfMsgAlloc (kind: int) (tailBytes: int) =
    let h = bufAlloc (wfTail + tailBytes + 8)
    if h > 0 then
        let a = bufAddrK (bufH h)
        kZero a wfTail
        kWr64 a 0 (int64 (kind ||| ((wfTail + tailBytes) <<< 16)))
        bufSetLen h (wfTail + tailBytes)
    h
let wfKind (h: int) = int (kRd64 (bufAddrK (bufH h)) 0) &&& 0xFFFF
let wfBodyK (h: int) : KPtr = kAdd (bufAddrK (bufH h)) 8
let wfTailK (h: int) : KPtr = kAdd (bufAddrK (bufH h)) wfTail
let wfSend (ring: int) (h: int) =
    if ring = 0 then
        bufRelease h
        0
    elif ringTryWriteWake ring h = 1 then 1
    else
        bufRelease h
        0

// MAC addresses travel as lo (bytes 0..3) / hi (bytes 4..5)
let putMac (lo: int) (hi: int) =
    let mutable i = 0
    while i < 6 do
        let b = if i < 4 then (lo >>> (8 * i)) &&& 0xFF else (hi >>> (8 * (i - 4))) &&& 0xFF
        putx8 b
        if i < 5 then putc 58
        i <- i + 1
/// TSC ticks in ms milliseconds (int64: 60 s of TSC passes 2^31)
let wfMsL (ms: int) : int64 = int64 ms * 1000L * int64 (if tscPerUs > 0 then tscPerUs else 1000)
// 32-bit struct fields read back zero-extended: sign-extend dBm values for printing
// (int32-clean: under a 32-bit int the field is already signed and this is the identity)
let wfSx32 (v: int) = if (int64 v &&& 0x80000000L) <> 0L then int (int64 v - 0x100000000L) else v
let wfNowMs () : int = int (int64 (cpuRdtsc ()) / wfMsL 1)
// Yielding sleep (delayUs spins and starves the other native procs on -smp 1)
let wfSleepMs (ms: int) = syncUs Never (ms * 1000) |> ignore

// ---------------------------------------------------------------- boot-time rings
// Created by wifiInit (kernel init) before any Wi-Fi proc runs; never change.
let mutable wfRegRing = 0        // drivers -> wlan (multi-producer: wfRegLock)
let mutable wfRegLock : KPtr = kptrNull
let mutable wfAppRing = 0        // clients -> wlan: WuOpen
let mutable wfSuppRing = 0       // wlan -> supplicant
let mutable wfSuppOut = 0        // supplicant -> wlan

let wifiInit () =
    if wfRegRing = 0 then
        wfRegRing <- ringCreate 16
        wfAppRing <- ringCreate 16
        wfSuppRing <- ringCreate 64
        wfSuppOut <- ringCreate 64
        wfRegLock <- pageAllocContiguousK 1
        if wfRegLock <> kptrNull then kWr64 wfRegLock 0 0L

// Driver side: announce a device.  1 = sent.
let wfDrvRegister (chip: int) (caps: int) (macLo: int) (macHi: int) (cmdRing: int) (evtRing: int) (rfkill: int) (bdf: int) =
    let h = wfMsgAlloc wfkRegister 0
    if h <= 0 then 0
    else
        let mutable m = kStruct<WfRegister> (wfBodyK h)
        m.chip <- chip
        m.caps <- caps
        m.macLo <- macLo
        m.macHi <- macHi
        m.cmdRing <- int64 cmdRing
        m.evtRing <- int64 evtRing
        m.rfkill <- rfkill
        m.bdf <- bdf
        spinLock (kRaw wfRegLock)
        let ok = ringTryWriteWake wfRegRing h
        spinUnlock (kRaw wfRegLock)
        if ok = 0 then bufRelease h
        ok

let wfDrvDone (evtRing: int) (cookie: int) (op: int) (status: int) (arg: int) =
    let h = wfMsgAlloc wfkDone 0
    if h > 0 then
        let mutable m = kStruct<WfDone> (wfBodyK h)
        m.cookie <- cookie
        m.op <- op
        m.status <- status
        m.arg <- arg
        wfSend evtRing h |> ignore

let wfDrvEvent (evtRing: int) (kind: int) (code: int) (arg: int) =
    let h = wfMsgAlloc kind 0
    if h > 0 then
        let mutable m = kStruct<WfEvent> (wfBodyK h)
        m.code <- code
        m.arg <- arg
        wfSend evtRing h |> ignore

// ---------------------------------------------------------------- 802.11 bits
let fcProbeReq = 0x40
let fcProbeResp = 0x50
let fcBeacon = 0x80
let fcAuth = 0xB0
let fcDeauth = 0xC0
let fcDisassoc = 0xA0
let fcAssocReq = 0x00
let fcAssocResp = 0x10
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

// Firmware from the firmware service (os/fwsvc.fs: ESP:/firmware/<path>).
// reply = the calling proc's own fwClientOpen () ring.  0 when missing.
let wfFwGet (reply: int) (name: string) =
    let h = fwLoad reply name 120000000
    if h <= 0 then
        putS "[WLAN] firmware "
        putS name
        putS ": status "
        putd h
        nl ()
        0
    else h

// ---------------------------------------------------------------- typed (int32 port) helpers
// KPtr views of WF message bufs and byte helpers on KPtr (os/addr.fs), for the
// int32-clean files (wpa.fs first; the rest of the stack moves over set by set).
// Ring items and buf handles stay plain ints until M6 (RingH/MsgH).
let kRd16be (k: KPtr) (o: int) = (kRd8 k o <<< 8) ||| kRd8 k (o + 1)
let kWr16be (k: KPtr) (o: int) (v: int) =
    kWr8 k o ((v >>> 8) &&& 0xFF)
    kWr8 k (o + 1) (v &&& 0xFF)
let kRd16le (k: KPtr) (o: int) = kRd16 k o &&& 0xFFFF
let kWr16le (k: KPtr) (o: int) (v: int) = kWr16 k o v
/// 48-bit little-endian counter (EAPOL-Key RSC, PN) as int64
let kRd48le (k: KPtr) (o: int) : int64 = (int64 (kRd32 k o) &&& 0xFFFFFFFFL) ||| (int64 (kRd16le k (o + 4)) <<< 32)
let kBytesEq (a: KPtr) (b: KPtr) (n: int) =
    let mutable ok = 1
    let mutable i = 0
    while i < n && ok = 1 do
        if kRd8 a i <> kRd8 b i then ok <- 0
        i <- i + 1
    ok
let kMacPut (k: KPtr) (o: int) (lo: int) (hi: int) =
    kWr32 k o lo
    kWr16 k (o + 4) hi
let kPutAscii (k: KPtr) (s: string) =
    let mutable i = 0
    while i < s.Length do
        kWr8 k i (int s.[i])
        i <- i + 1
let kPutBytesStr (k: KPtr) (n: int) =
    let mutable i = 0
    while i < n do
        let c = kRd8 k i
        putc (if c >= 32 && c < 127 then c else 63)
        i <- i + 1
/// fw_cfg string option opt/fsc/<name> into dst (max n bytes); returns length, 0 if absent
let wfCfgStrK (name: string) (dst: KPtr) (n: int) =
    let key = fwcfgFind name
    if key = 0 then 0
    else
        fwcfgSel key
        let mutable len = 0
        let mutable go = 1
        while go = 1 && len < n do
            let c = fwcfgByte ()
            if c = 0 then go <- 0
            else
                kWr8 dst len c
                len <- len + 1
        len
let kMacLo (k: KPtr) (o: int) = kRd32 k o
let kMacHi (k: KPtr) (o: int) = kRd16le k (o + 4)
/// first IE with this id in [p, p+len); kptrNull when absent
let ieFindK (p: KPtr) (len: int) (id: int) : KPtr =
    let mutable o = 0
    let mutable r = kptrNull
    while r = kptrNull && o + 2 <= len do
        let l = kRd8 p (o + 1)
        if o + 2 + l > len then o <- len
        elif kRd8 p o = id then r <- kAdd p o
        else o <- o + 2 + l
    r
let kBytesPut (k: KPtr) (o: int) (b: int[]) =
    let mutable i = 0
    while i < Array.length b do
        kWr8 k (o + i) b.[i]
        i <- i + 1

/// zeroed DMA memory owned by the calling proc (identity-mapped: kva = dma)
let wfDmaK (bytes: int) : KPtr =
    let pages = (bytes + 4095) / 4096
    let p = pageAllocContiguousK pages
    if p <> kptrNull then kZero p (pages * 4096)
    p
let kRd32be (k: KPtr) (o: int) = (kRd8 k o <<< 24) ||| (kRd8 k (o + 1) <<< 16) ||| (kRd8 k (o + 2) <<< 8) ||| kRd8 k (o + 3)
/// a 32-bit register read of all ones (device gone), true for both int widths
let wfAllOnes32 (v: int) = (v &&& 0xFFFF) = 0xFFFF && ((v >>> 16) &&& 0xFFFF) = 0xFFFF
/// 64-bit BAR from PCI config (BAR0 + BAR1 when 64-bit)
let wfBar64 (lo: int) (hi: int) : int64 =
    let l = int64 (lo &&& ~~~0xF) &&& 0xFFFFFFFFL
    if (lo &&& 6) = 4 then (int64 hi <<< 32) ||| l else l
let kLlcSnapOk (p: KPtr) =
    if kRd8 p 0 = 0xAA && kRd8 p 1 = 0xAA && kRd8 p 2 = 3 && kRd8 p 3 = 0 && kRd8 p 4 = 0 && kRd8 p 5 = 0 then 1 else 0
/// the 802.3 frame of a netdev buf (netdev.fs's ndFrame, typed)
let wfNdFrameK (h: int) : KPtr = kAdd (bufAddrK (bufH h)) ndHeadroom
