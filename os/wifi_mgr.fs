module WifiMgr

// ============================================================================
// Cross-process Wi-Fi & Network Manager actor (zero cross-heap GC pointers).
//
// Owns:
//   * wlan user API endpoints (wukScan, wukBss, wukScanEnd, wukConnect,
//     wukDisconnect, wukStatus, wukEvent) when a Wi-Fi adapter is present
//   * a NetEndpoint to netsvc (nmOpen, nmWatch) to mirror live IPv4/gateway
//     for both Wi-Fi and wired NICs
//
// Publishes all state in a single contiguous 4 KiB kernel page guarded by a
// SpinLock so OsPanel, NetworkApp, and Sshd can read status/scan results and
// enqueue commands (Scan, Connect, Disconnect, DhcpRenew) safely across heaps.
//
// netsvc runs DHCP on link-up; DhcpRenew reports the active lease or
// waits for the next binding, with a bounded user-visible deadline.
// ============================================================================

type WifiMgrPorts = {
    Requests: SendEndpoint
    Replies: RecvEndpoint
    Network: NetEndpoint
    Device: int
}

// Published connection states (stored at offState)
[<Literal>]
let StateNoAdapter = 0
[<Literal>]
let StateIdle = 1
[<Literal>]
let StateScanning = 2
[<Literal>]
let StateConnecting = 3
[<Literal>]
let StateConnected = 4
[<Literal>]
let StateOnline = 5
[<Literal>]
let StateRadioFailed = 6

// Command codes (ring values)
[<Literal>]
let private CmdScan = 1
[<Literal>]
let private CmdConnect = 2
[<Literal>]
let private CmdDisconnect = 3
[<Literal>]
let private CmdDhcp = 4

// Scan cache bounds
[<Literal>]
let MaxScan = 24
[<Literal>]
let private MaxSsid = 32
[<Literal>]
let private MaxPass = 63
[<Literal>]
let private MaxStatusMsg = 120

// Shared 4 KiB page layout (scalar offsets, all 4-byte aligned except lock at 0)
[<Literal>]
let private offLock = 0          // SpinLock (8 bytes)
[<Literal>]
let private offGen = 8           // monotonic generation counter
[<Literal>]
let private offAdapter = 12      // 0 absent, 1 service wired, -1 present but service stopped
[<Literal>]
let private offState = 16        // State*
[<Literal>]
let private offSec = 20          // wfSecOpen / wfSecWpa2 / wfSecWpa3
[<Literal>]
let private offRssi = 24         // signed dBm
[<Literal>]
let private offChan = 28         // channel
[<Literal>]
let private offIp = 32           // IPv4 packed big-endian (same as NetMsg.ip)
[<Literal>]
let private offGw = 36           // gateway IPv4
[<Literal>]
let private offPrefix = 40       // prefix length (e.g. 24)
[<Literal>]
let private offMbps = 44         // link speed Mbps
[<Literal>]
let private offIsWifi = 48       // 1 if active IP is on ndKindWifi
[<Literal>]
let private offReady = 52        // 1 if wlan reported radio ready (arg2 <> 0)
[<Literal>]
let private offScanCount = 56    // 0..MaxScan
[<Literal>]
let private offSsidLen = 60      // 0..MaxSsid
[<Literal>]
let private offSsid = 64         // 32 bytes (64..95)
[<Literal>]
let private offMsgLen = 96       // 0..MaxStatusMsg
[<Literal>]
let private offMsg = 100         // 124 bytes (100..223)
[<Literal>]
let private offScanGen = 228
[<Literal>]
let private offCmdSsidLen = 232
[<Literal>]
let private offCmdPassLen = 236
[<Literal>]
let private offCmdSsid = 240     // 32 bytes (240..271)
[<Literal>]
let private offCmdPass = 272     // 64 bytes (272..335)
[<Literal>]
let private offScanBase = 384    // 24 * 48 = 1152 bytes (384..1535)
[<Literal>]
let private scanStride = 48      // +0 len, +4 rssi, +8 chan, +12 sec, +16 ssid[32]
[<Literal>]
let private offListeners = 1536
[<Literal>]
let private listenerCount = 16

// Cross-process scalar handles (KPtr + int ring handle, zero GC pointers)
let mutable private shmPage : KPtr = kptrNull
let mutable private cmdRing : int = 0

let prepare () : bool =
    if not (kIsNull shmPage) && cmdRing <> 0 then true
    else
        let p = pageAllocContiguousK 1
        if kIsNull p then false
        else
            kZero p 4096<bytes>
            let r = ringCreate 16
            if r = 0 then
                pageFreeContiguousK p 1<pages>
                false
            else
                shmPage <- p
                cmdRing <- r
                true

let private lockShm () =
    spinLockK shmPage

let private unlockShm () =
    spinUnlockK shmPage

let private rdI32 (off: int) : int =
    kRd32 shmPage (off * 1<bytes>)

let private wrI32 (off: int) (v: int) =
    kWr32 shmPage (off * 1<bytes>) v

// A single token per subscriber coalesces changes. Register before reading
// the initial snapshot; the generation, not the token count, is authoritative.
let subscribe () : int =
    if kIsNull shmPage then 0
    else
        let ring = ringCreate 2
        if ring = 0 then 0
        else
            lockShm ()
            let mutable i = 0
            while i < listenerCount && rdI32 (offListeners + 4 * i) <> 0 do
                i <- i + 1
            if i < listenerCount then wrI32 (offListeners + 4 * i) ring
            unlockShm ()
            if i < listenerCount then ring
            else
                ringFree ring
                0

let unsubscribe (ring: int) =
    if ring <> 0 && not (kIsNull shmPage) then
        lockShm ()
        let mutable i = 0
        while i < listenerCount && rdI32 (offListeners + 4 * i) <> ring do
            i <- i + 1
        if i < listenerCount then wrI32 (offListeners + 4 * i) 0
        unlockShm ()
        if i < listenerCount then ringFree ring

let changeEvent (ring: int) = if ring = 0 then Never else Recv ring

let private bumpGenLocked () =
    let g = rdI32 offGen + 1
    wrI32 offGen (if g <= 0 then 1 else g)
    for i = 0 to listenerCount - 1 do
        let ring = rdI32 (offListeners + 4 * i)
        if ring <> 0 then ringTryWriteWake ring 1 |> ignore

let private writeBytesStrLocked (off: int) (maxLen: int) (s: string) : int =
    let dst = kAdd shmPage (off * 1<bytes>)
    let n = min maxLen (int (strByteLen s))
    if n > 0 then
        for i = 0 to n - 1 do
            kWr8 dst (i * 1<bytes>) (strByteAt s i)
    if n < maxLen then
        kWr8 dst (n * 1<bytes>) 0
    n

let private sameBytesLocked off len (s: string) =
    let mutable i = 0
    while i < len && kRd8 shmPage ((off + i) * 1<bytes>) = strByteAt s i do
        i <- i + 1
    i = len

let private readStrLocked (offLen: int) (offBytes: int) (maxLen: int) : string =
    let n = rdI32 offLen
    if n <= 0 then ""
    else
        let cl = min n maxLen
        strFromBytes (kAdd shmPage (offBytes * 1<bytes>)) (cl * 1<bytes>)

let private setStatusMsgLocked (msg: string) =
    let n = writeBytesStrLocked offMsg MaxStatusMsg msg
    wrI32 offMsgLen n

let private updateLocked st (msg: string) changed =
    let n = min MaxStatusMsg (int (strByteLen msg))
    let newMsg = n <> rdI32 offMsgLen || not (sameBytesLocked offMsg n msg)
    if changed || st <> rdI32 offState || newMsg then
        wrI32 offState st
        if newMsg then setStatusMsgLocked msg
        bumpGenLocked ()

let private setStatusMsg (msg: string) =
    if not (kIsNull shmPage) then
        lockShm ()
        updateLocked (rdI32 offState) msg false
        unlockShm ()

let private setStateAndMsg (st: int) (msg: string) =
    if not (kIsNull shmPage) then
        lockShm ()
        updateLocked st msg false
        unlockShm ()

// ============================================================================
// Pure formatting helpers (safe to call from any process)
// ============================================================================

let private intToDec (v: int) : string =
    if v = 0 then "0"
    elif v = -2147483648 then "-2147483648"
    else
        let neg = v < 0
        let mutable n = if neg then -v else v
        let mutable out = ""
        while n > 0 do
            out <- string (char (48 + (n % 10))) + out
            n <- n / 10
        if neg then "-" + out else out

let formatIpv4 (ip: int) : string =
    if ip = 0 then "0.0.0.0"
    else
        let a = (ip >>> 24) &&& 0xFF
        let b = (ip >>> 16) &&& 0xFF
        let c = (ip >>> 8) &&& 0xFF
        let d = ip &&& 0xFF
        intToDec a + "." + intToDec b + "." + intToDec c + "." + intToDec d

let secName (sec: int) : string =
    if sec = wfSecOpen then "Open"
    elif sec = wfSecWpa2 then "WPA2"
    elif sec = wfSecWpa3 then "WPA3"
    else "Sec?"

let stateName (st: int) : string =
    if st = StateNoAdapter then "No Adapter"
    elif st = StateIdle then "Disconnected"
    elif st = StateScanning then "Scanning..."
    elif st = StateConnecting then "Connecting..."
    elif st = StateConnected then "Connected"
    elif st = StateOnline then "Online (DHCP)"
    elif st = StateRadioFailed then "Wi-Fi unavailable"
    else "Unknown"

// ============================================================================
// Public read helpers (snapshot under SpinLock; zero cross-heap pointers)
// ============================================================================

let getGen () : int =
    if kIsNull shmPage then 0 else rdI32 offGen

let getScanGen () : int =
    if kIsNull shmPage then 0 else rdI32 offScanGen

let getState () : int =
    if kIsNull shmPage then StateNoAdapter
    else
        lockShm ()
        let v = rdI32 offState
        unlockShm ()
        v

let hasAdapter () : bool =
    if kIsNull shmPage then false
    else
        lockShm ()
        let v = rdI32 offAdapter
        unlockShm ()
        v <> 0

let radioFailed () = not (kIsNull shmPage) && rdI32 offAdapter < 0
let radioReady () = not (kIsNull shmPage) && rdI32 offReady <> 0

let getSsid () : string =
    if kIsNull shmPage then ""
    else
        lockShm ()
        let s = readStrLocked offSsidLen offSsid MaxSsid
        unlockShm ()
        s

let getIp () : int =
    if kIsNull shmPage then 0
    else
        lockShm ()
        let v = rdI32 offIp
        unlockShm ()
        v

let getGateway () : int =
    if kIsNull shmPage then 0
    else
        lockShm ()
        let v = rdI32 offGw
        unlockShm ()
        v

let getPrefix () : int =
    if kIsNull shmPage then 0
    else
        lockShm ()
        let v = rdI32 offPrefix
        unlockShm ()
        v

let getRssi () : int =
    if kIsNull shmPage then 0
    else
        lockShm ()
        let v = wfSx32 (rdI32 offRssi)
        unlockShm ()
        v

let getSecurity () : int =
    if kIsNull shmPage then wfSecOpen
    else
        lockShm ()
        let v = rdI32 offSec
        unlockShm ()
        v

let getChannel () : int =
    if kIsNull shmPage then 0
    else
        lockShm ()
        let v = rdI32 offChan
        unlockShm ()
        v

let isNetWifi () : bool =
    if kIsNull shmPage then false
    else
        lockShm ()
        let v = rdI32 offIsWifi
        unlockShm ()
        v <> 0

let getStatusMsg () : string =
    if kIsNull shmPage then "Network manager not started"
    else
        lockShm ()
        let s = readStrLocked offMsgLen offMsg MaxStatusMsg
        unlockShm ()
        s

let getScanCount () : int =
    if kIsNull shmPage then 0
    else
        lockShm ()
        let n = rdI32 offScanCount
        unlockShm ()
        if n < 0 then 0 elif n > MaxScan then MaxScan else n

let getScanEntry (i: int) : struct (string * int * int * int) =
    if kIsNull shmPage || i < 0 || i >= MaxScan then struct ("", 0, 0, 0)
    else
        lockShm ()
        let count = rdI32 offScanCount
        let res =
            if i >= count then struct ("", 0, 0, 0)
            else
                let off = offScanBase + i * scanStride
                let len = rdI32 off
                let rssi = wfSx32 (rdI32 (off + 4))
                let chan = rdI32 (off + 8)
                let sec = rdI32 (off + 12)
                let ssid =
                    if len <= 0 then ""
                    else
                        let cl = min len MaxSsid
                        strFromBytes (kAdd shmPage ((off + 16) * 1<bytes>)) (cl * 1<bytes>)
                struct (ssid, rssi, chan, sec)
        unlockShm ()
        res

let formatTopBarLabel () : string =
    if kIsNull shmPage then "Network"
    else
        lockShm ()
        let adapter = rdI32 offAdapter <> 0
        let st = rdI32 offState
        let ip = rdI32 offIp
        let ssid = readStrLocked offSsidLen offSsid MaxSsid
        unlockShm ()
        if st = StateScanning then "Scanning..."
        elif st = StateConnecting then "Wi-Fi: ..."
        elif (st = StateOnline || st = StateConnected) && ssid.Length > 0 then
            let full = "Wi-Fi: " + ssid
            if full.Length > 15 then full.Substring(0, 13) + ".." else full
        elif ip <> 0 then
            "Net: " + formatIpv4 ip
        elif adapter then "Wi-Fi"
        else "Network"

let formatStatusText () : string =
    if kIsNull shmPage then "Network manager not started\n"
    else
        lockShm ()
        let adapter = rdI32 offAdapter <> 0
        let st = rdI32 offState
        let ip = rdI32 offIp
        let gw = rdI32 offGw
        let pfx = rdI32 offPrefix
        let rssi = wfSx32 (rdI32 offRssi)
        let chan = rdI32 offChan
        let sec = rdI32 offSec
        let scanN = rdI32 offScanCount
        let ssid = readStrLocked offSsidLen offSsid MaxSsid
        let msg = readStrLocked offMsgLen offMsg MaxStatusMsg
        unlockShm ()
        let mutable s = "state=" + stateName st
        if adapter then s <- s + " adapter=wifi"
        else s <- s + " adapter=wired-only"
        if ssid.Length > 0 then
            s <- s + " ssid=\"" + ssid + "\" ch=" + intToDec chan + " rssi=" + intToDec rssi + "dBm sec=" + secName sec
        if ip <> 0 then
            s <- s + " ip=" + formatIpv4 ip + "/" + intToDec pfx + " gw=" + formatIpv4 gw
        s <- s + " scans=" + intToDec scanN
        if msg.Length > 0 then s <- s + " msg=\"" + msg + "\""
        s + "\n"

let formatScanText () : string =
    let n = getScanCount ()
    if n <= 0 then "no Wi-Fi networks cached (try wifi.scan())\n"
    else
        let mutable out = ""
        for i = 0 to n - 1 do
            let struct (ssid, rssi, chan, sec) = getScanEntry i
            out <- out + ssid + "  ch=" + intToDec chan + "  " + intToDec rssi + "dBm  " + secName sec + "\n"
        out

// ============================================================================
// Public command helpers (safe from OsPanel, NetworkApp, Sshd)
// ============================================================================

// Serialize producers. Do not publish a pending UI state until the actor
// actually gets a command onto the station endpoint.
let private enqueueCmd (code: int) =
    if not (kIsNull shmPage) && cmdRing <> 0 then
        lockShm ()
        if code <> CmdDhcp && rdI32 offAdapter < 0 then
            updateLocked (rdI32 offState) "Wi-Fi driver stopped. Open Log for details." false
        elif code <> CmdDhcp && rdI32 offAdapter = 0 then
            updateLocked (rdI32 offState) "No Wi-Fi adapter present" false
        elif ringTryWriteWake cmdRing code <> 1 then
            updateLocked (rdI32 offState) "Network command queue full. Please retry." false
            if code = CmdScan then putS "[WIFI-MGR] scan queue full\n"
        unlockShm ()

let requestScan () : unit = enqueueCmd CmdScan

let requestConnect (ssid: string) (pass: string) : unit =
    if not (kIsNull shmPage) && cmdRing <> 0 then
        if not (hasAdapter ()) then
            setStatusMsg "No Wi-Fi adapter present"
        elif ssid.Length = 0 || int (strByteLen ssid) > MaxSsid then
            setStatusMsg "Invalid SSID length"
        elif int (strByteLen pass) > MaxPass then
            setStatusMsg "Invalid passphrase length"
        else
            lockShm ()
            // One credential slot. The consumer must lock before reading it.
            if rdI32 offAdapter < 0 then
                updateLocked (rdI32 offState) "Wi-Fi driver stopped. Open Log for details." false
            elif rdI32 offCmdSsidLen <> 0 || ringTryWriteWake cmdRing CmdConnect <> 1 then
                updateLocked (rdI32 offState) "Network command busy. Please retry." false
            else
                wrI32 offCmdSsidLen (writeBytesStrLocked offCmdSsid MaxSsid ssid)
                wrI32 offCmdPassLen (writeBytesStrLocked offCmdPass MaxPass pass)
            unlockShm ()

let requestDisconnect () : unit = enqueueCmd CmdDisconnect
let requestDhcp () : unit = enqueueCmd CmdDhcp

// ============================================================================
// Actor internals
// ============================================================================

type private ScanEntry = {
    Ssid: string
    Rssi: int
    Chan: int
    Sec: int
}

let private publishScanResults (entries: ResizeArray<ScanEntry>) (after: int) =
    // Deduplicate by SSID keeping strongest RSSI, then sort strongest first
    let dedup = ResizeArray<ScanEntry>()
    for i = 0 to entries.Count - 1 do
        let e = entries.[i]
        let mutable idx = -1
        for j = 0 to dedup.Count - 1 do
            if dedup.[j].Ssid = e.Ssid then idx <- j
        if idx >= 0 then
            if e.Rssi > dedup.[idx].Rssi then dedup.[idx] <- e
        else
            dedup.Add e
    // Selection sort descending by RSSI
    for i = 0 to dedup.Count - 2 do
        let mutable best = i
        for j = i + 1 to dedup.Count - 1 do
            if dedup.[j].Rssi > dedup.[best].Rssi then best <- j
        if best <> i then
            let tmp = dedup.[i]
            dedup.[i] <- dedup.[best]
            dedup.[best] <- tmp
    let keep = min MaxScan dedup.Count
    lockShm ()
    let mutable changed = rdI32 offScanCount <> keep
    for i = 0 to keep - 1 do
        let e = dedup.[i]
        let off = offScanBase + i * scanStride
        let n = int (strByteLen e.Ssid)
        if rdI32 off <> n || wfSx32 (rdI32 (off + 4)) <> e.Rssi || rdI32 (off + 8) <> e.Chan ||
           rdI32 (off + 12) <> e.Sec || not (sameBytesLocked (off + 16) n e.Ssid) then
            changed <- true
            wrI32 (off + 4) e.Rssi
            wrI32 (off + 8) e.Chan
            wrI32 (off + 12) e.Sec
            wrI32 off (writeBytesStrLocked (off + 16) MaxSsid e.Ssid)
    if changed then
        wrI32 offScanCount keep
        wrI32 offScanGen (rdI32 offScanGen + 1)
    updateLocked after ("Found " + intToDec keep + " network(s)") changed
    unlockShm ()

let private wfSendCmd (tx: SendEndpoint) (kind: int) (tail: KPtr) (tl: int) (fill: KPtr -> unit) =
    let h = wfMsgAlloc kind tl
    if h > 0 then
        fill (wfBody h)
        if tl > 0 && not (kIsNull tail) then kCopy (wfTailAddr h) tail (tl * 1<bytes>)
        wfSend tx h = 1
    else false

let private wifiMgrMain (ports: WifiMgrPorts) =
    bufCapStrict ()
    let mutable radioAlive = int64 ports.Replies <> 0L
    let mutable networkAlive = true
    let scratch = if radioAlive then pageAllocK () else kptrNull
    if radioAlive && kIsNull scratch then
        putS "[WIFI-MGR] FAIL alloc scratch\n"
        lockShm ()
        wrI32 offAdapter -1
        updateLocked StateRadioFailed "Wi-Fi manager out of memory" true
        unlockShm ()
    else
        putS (if radioAlive then "[WIFI-MGR] started (wifi + net)\n" else "[WIFI-MGR] started (net-only / no Wi-Fi card)\n")
        let links = Array.init ndMax (fun _ -> NetworkState.empty ())
        let offline = NetworkState.empty ()
        let mutable associated = false
        let mutable disconnecting = false
        let scanBuf = ResizeArray<ScanEntry>()
        let mutable epoch = 1
        let mutable scanId = 0
        let mutable scanDeadline = deadlineNever
        let mutable initialScanDone = false
        let mutable dhcpUntil = if radioAlive then deadlineNever else deadlineInMs 15000L<ms>
        let mutable manualDhcp = false
        let mutable netSubscription = nmOpen
        let mutable radioPending = radioAlive

        let applyLinks () =
            let best = NetworkState.choose links associated offline
            let wifi = if best.Wifi then 1 else 0
            let leased = best.Ip <> 0
            let acquired = leased && (manualDhcp || not radioAlive || best.Wifi)
            let manualDone = manualDhcp && acquired
            if acquired then
                manualDhcp <- false
                dhcpUntil <- deadlineNever
            lockShm ()
            let cur = rdI32 offState
            let oldIp = rdI32 offIp
            let oldMbps = rdI32 offMbps
            let changed =
                oldIp <> best.Ip || rdI32 offGw <> best.Gateway || rdI32 offPrefix <> best.Prefix ||
                oldMbps <> best.Mbps || rdI32 offIsWifi <> wifi
            if changed then
                wrI32 offIp best.Ip
                wrI32 offGw best.Gateway
                wrI32 offPrefix best.Prefix
                wrI32 offMbps best.Mbps
                wrI32 offIsWifi wifi
            let next =
                if not radioAlive then
                    if leased then StateOnline
                    elif rdI32 offAdapter < 0 then StateRadioFailed
                    else StateNoAdapter
                elif associated then (if best.Wifi && leased then StateOnline else StateConnected)
                else cur
            if manualDone then updateLocked next ("Lease active: " + formatIpv4 best.Ip) changed
            elif next = StateOnline && (cur <> next || oldIp <> best.Ip) then
                let label = if best.Wifi then "Online: " else "Wired link online: "
                updateLocked next (label + formatIpv4 best.Ip) changed
            elif next = StateConnected && cur <> next then
                dhcpUntil <- deadlineInMs 30000L<ms>
                updateLocked next "Connected, waiting for DHCP..." changed
            elif next = StateRadioFailed then
                updateLocked next "Wi-Fi driver stopped. Open Log for details." changed
            elif not radioAlive && not leased && (cur <> next || oldMbps <> best.Mbps) then
                if best.Mbps > 0 then
                    dhcpUntil <- deadlineInMs 15000L<ms>
                    updateLocked next "Ethernet connected, waiting for DHCP..." changed
                else updateLocked next "Ethernet disconnected" changed
            elif changed then bumpGenLocked ()
            unlockShm ()

        let handleNetMsg h =
            let m = netMsgOf h
            let nd = int m.nd
            if int m.op = nmWatch && nd >= 0 && nd < ndMax then
                let kind = int m.arg2
                let wifi = kind = ndKindWifi
                let eligible = kind <> ndKindVmNet && (not wifi || int m.sock = ports.Device)
                NetworkState.update links.[nd] eligible wifi (int m.arg3) (m.status > 0L) (int m.ip) (int m.arg) (int m.port)
                applyLinks ()
            bufRelease h

        // Only a successfully sent command supersedes queued station images.
        let sendCommand kind tail len fill =
            let id = if epoch = 2147483647 then 1 else epoch + 1
            let sent = radioAlive && wfSendCmd ports.Requests kind tail len (fun b ->
                let mutable m = kStruct<WuMsg> b
                m.requestId <- id
                fill b)
            if sent then epoch <- id
            sent

        let retireScan () =
            scanId <- 0
            scanDeadline <- deadlineNever

        let scanAfter () =
            let st = getState ()
            if st <> StateScanning then st
            elif isNetWifi () && getIp () <> 0 then StateOnline
            else StateIdle

        let startScan () =
            if scanId = 0 then
                let sent = sendCommand wukScan kptrNull 0 (fun _ -> ())
                putS "[WIFI-MGR] scan id="; putd epoch; putS " sent="; putd (if sent then 1 else 0); nl ()
                if sent then
                    initialScanDone <- true
                    scanBuf.Clear()
                    scanId <- epoch
                    // Allow the station's 25 s hardware watchdog to report first.
                    scanDeadline <- deadlineInMs 27000L<ms>
                    let st = getState ()
                    if st = StateIdle then setStateAndMsg StateScanning "Scanning for networks..."
                    else setStatusMsg "Scanning for networks..."
                else
                    setStatusMsg "Scan request failed. Click Scan to retry."

        let handleWlanMsg (h: int) =
            let k = wfKind h
            let m = kStruct<WuMsg> (wfBody h)
            if k = wukStatus && m.requestId = epoch then
                let ready = m.arg2 <> 0
                let rssi = wfSx32 m.rssi
                let wlanSt = m.state
                let blocked = wlanSt = wfStRfkill
                let missingEnd = NetworkState.lostSurvey scanId epoch m.requestId m.surveyId
                let wasAssociated = associated
                associated <- ready && wlanSt = wfStConnected
                if not associated && not manualDhcp then dhcpUntil <- deadlineNever
                if blocked || not ready then initialScanDone <- false
                if missingEnd || ((blocked || not ready) && scanId <> 0) then
                    putS "[WIFI-MGR] scan retired without completion id="; putd scanId; nl ()
                    retireScan ()
                    scanBuf.Clear()
                lockShm ()
                let cur = rdI32 offState
                let next =
                    if blocked || not ready then StateIdle
                    elif associated then cur // applyLinks reconciles both streams below
                    elif wlanSt = wfStAuth || wlanSt = wfStAssoc || wlanSt = wfStHandshake then StateConnecting
                    elif scanId <> 0 then StateScanning
                    // Directed scans belong to association, not the UI survey.
                    elif wlanSt = wfStScanning && cur = StateConnecting then StateConnecting
                    else StateIdle
                let readyBit = if ready then 1 else 0
                let changed =
                    rdI32 offReady <> readyBit || rdI32 offChan <> m.chan ||
                    wfSx32 (rdI32 offRssi) <> rssi || rdI32 offSec <> m.sec
                if changed then
                    wrI32 offReady readyBit
                    wrI32 offChan m.chan
                    wrI32 offRssi rssi
                    wrI32 offSec m.sec
                let disconnected = disconnecting && next = StateIdle
                if disconnected then
                    disconnecting <- false
                    wrI32 offSsidLen 0
                if blocked then updateLocked next "Radio disabled by RF-kill" changed
                elif not ready then updateLocked next "Waiting for Wi-Fi radio..." changed
                elif missingEnd then updateLocked next "Scan reply lost. Click Scan to retry." changed
                elif disconnected || (not associated && next = StateIdle && cur <> StateIdle) then
                    updateLocked next "Disconnected" (changed || disconnected)
                elif next <> cur || changed then
                    wrI32 offState next
                    bumpGenLocked ()
                unlockShm ()
                if associated <> wasAssociated then applyLinks ()
                if ready && not blocked && not associated && not initialScanDone && next = StateIdle then
                    initialScanDone <- true
                    startScan ()
            elif k = wukBss && scanId <> 0 && m.requestId = scanId then
                if m.ssidLen > 0 && m.ssidLen <= MaxSsid && wfFits h m.ssidLen then
                    let ssid = strFromBytes (wfTailAddr h) (m.ssidLen * 1<bytes>)
                    scanBuf.Add { Ssid = ssid; Rssi = wfSx32 m.rssi; Chan = m.chan; Sec = m.sec }
            elif k = wukScanEnd && scanId <> 0 && m.requestId = scanId then
                putS "[WIFI-MGR] scan end id="; putd scanId; putS " status="; putd m.status
                putS " received="; putd scanBuf.Count; putS "/"; putd m.arg; nl ()
                retireScan ()
                let after = scanAfter ()
                if m.status = 0 && m.arg = scanBuf.Count then publishScanResults scanBuf after
                elif m.status = 110 then setStateAndMsg after "Scan timed out. Click Scan to retry."
                elif m.status = 0 then setStateAndMsg after "Incomplete scan. Click Scan to retry."
                else setStateAndMsg after ("Scan failed (err " + intToDec m.status + "). Click Scan to retry.")
                scanBuf.Clear()
            elif k = wukEvent && m.requestId = epoch then
                let ev = m.op
                associated <- ev = 1
                if not associated && not manualDhcp then dhcpUntil <- deadlineNever
                if ev = 2 then
                    disconnecting <- false
                    lockShm ()
                    let changed = rdI32 offSsidLen <> 0
                    wrI32 offSsidLen 0
                    updateLocked StateIdle "Disconnected" changed
                    unlockShm ()
                elif ev = 3 then
                    setStateAndMsg StateConnecting "Roaming..."
                elif ev = 4 then
                    initialScanDone <- false
                    if scanId <> 0 then retireScan ()
                    if m.arg <> 0 then setStateAndMsg StateIdle "RF-kill enabled"
                    else setStateAndMsg StateIdle "RF-kill cleared"
                elif ev = 5 then
                    setStateAndMsg StateIdle ("Connect failed (err " + intToDec m.arg + ")")
                applyLinks ()
            bufRelease h

        let processCmd (cmd: int) =
            if cmd = CmdScan then startScan ()
            elif cmd = CmdConnect then
                lockShm ()
                let sl = rdI32 offCmdSsidLen
                let pl = rdI32 offCmdPassLen
                kCopy scratch (kAdd shmPage (offCmdSsid * 1<bytes>)) (sl * 1<bytes>)
                if pl > 0 then kCopy (kAdd scratch (sl * 1<bytes>)) (kAdd shmPage (offCmdPass * 1<bytes>)) (pl * 1<bytes>)
                kZero (kAdd shmPage (offCmdPass * 1<bytes>)) 64<bytes>
                wrI32 offCmdSsidLen 0
                wrI32 offCmdPassLen 0
                unlockShm ()
                let sent = sendCommand wukConnect scratch (sl + pl) (fun b ->
                    let mutable m = kStruct<WuMsg> b
                    m.ssidLen <- sl
                    m.pwLen <- pl)
                if sent then
                    retireScan ()
                    let ssid = strFromBytes scratch (sl * 1<bytes>)
                    lockShm ()
                    wrI32 offSsidLen (writeBytesStrLocked offSsid MaxSsid ssid)
                    updateLocked StateConnecting ("Connecting to " + ssid + "...") false
                    unlockShm ()
                    associated <- false
                    disconnecting <- false
                    dhcpUntil <- deadlineNever
                    manualDhcp <- false
                    applyLinks ()
                else setStatusMsg "Connect request failed. Please retry."
                kZero scratch 128<bytes>
            elif cmd = CmdDisconnect then
                if sendCommand wukDisconnect kptrNull 0 (fun _ -> ()) then
                    retireScan ()
                    associated <- false
                    manualDhcp <- false
                    dhcpUntil <- deadlineNever
                    disconnecting <- true
                    setStateAndMsg StateIdle "Disconnecting..."
                    applyLinks ()
                else setStatusMsg "Disconnect request failed. Please retry."
            elif cmd = CmdDhcp then
                if networkAlive then
                    manualDhcp <- true
                    dhcpUntil <- deadlineInMs (if radioAlive then 20000L<ms> else 15000L<ms>)
                    if getIp () = 0 then setStatusMsg "Waiting for DHCP lease..."
                    applyLinks ()
                else setStatusMsg "Network service stopped"

        let commands = Recv cmdRing
        let station =
            if not radioAlive then Never
            else Wrap(endpointRecvEvent ports.Replies, fun h ->
                if h = ENDPOINT_CLOSED then -2
                else
                    if wfTake ports.Replies h then handleWlanMsg h
                    0)
        let network = Wrap(netRecvEvent ports.Network, fun h ->
            if h = ENDPOINT_CLOSED then -3
            else
                if netTake ports.Network h = 1 then handleNetMsg h
                0)
        let events = [| commands; station; network |]
        let ready = sourcesCreate events
        while true do
            // FIFO: enqueue Open exactly once before Watch. Wait for the
            // actual missing resource, keeping replies and commands live.
            let mutable retry = Never
            let mutable enqueue = netSubscription <> 0
            while enqueue do
                enqueue <- false
                let room = netRequestRoom ports.Network
                if room < 0 then retry <- Always -3
                elif room = 0 then retry <- Wrap(netRequestWritable ports.Network, fun _ -> 0)
                else
                    let epoch0 = bufGeneration ()
                    let h = netMsgAlloc netSubscription
                    if h <= 0 then retry <- Wrap(BuffersChanged epoch0, fun _ -> 0)
                    elif netSend ports.Network h <> 1 then
                        bufRelease h
                        retry <- Always -3
                    elif netSubscription = nmOpen then
                        netSubscription <- nmWatch
                        enqueue <- true
                    else netSubscription <- 0
            if radioPending then
                let room = endpointSendRoom ports.Requests
                if room < 0 then retry <- Choose(Always -2, retry)
                elif room = 0 then retry <- Choose(Wrap(EndpointWritable(ports.Requests, 1), fun _ -> 0), retry)
                else
                    let epoch0 = bufGeneration ()
                    let h = wfMsgAlloc wukWatch 0
                    if h <= 0 then retry <- Choose(Wrap(BuffersChanged epoch0, fun _ -> 0), retry)
                    else
                        let mutable m = kStruct<WuMsg> (wfBody h)
                        m.requestId <- epoch
                        if wfSend ports.Requests h = 1 then radioPending <- false
                        else retry <- Choose(Always -2, retry)
            let selected = sourcesWait ready retry (deadlineEarliest scanDeadline dhcpUntil)
            if selected = -2 then
                endpointCloseRecv ports.Replies |> ignore
                endpointCloseSend ports.Requests |> ignore
                events.[1] <- Never
                sourcesRefresh ready
                radioAlive <- false
                associated <- false
                retireScan ()
                scanBuf.Clear()
                radioPending <- false
                if not manualDhcp then dhcpUntil <- deadlineNever
                lockShm ()
                wrI32 offAdapter -1
                wrI32 offReady 0
                wrI32 offScanCount 0
                wrI32 offScanGen (rdI32 offScanGen + 1)
                wrI32 offSsidLen 0
                wrI32 offChan 0
                wrI32 offRssi 0
                updateLocked StateRadioFailed "Wi-Fi driver stopped. Open Log for details." true
                unlockShm ()
                applyLinks ()
            elif selected = -3 then
                netCloseEndpoint ports.Network
                events.[2] <- Never
                sourcesRefresh ready
                networkAlive <- false
                netSubscription <- 0
                for i = 0 to links.Length - 1 do links.[i] <- offline
                applyLinks ()
                dhcpUntil <- deadlineNever
                manualDhcp <- false
                setStatusMsg "Network service stopped"
            elif selected > 0 then processCmd selected
            if deadlinePassed scanDeadline then
                putS "[WIFI-MGR] scan timeout id="; putd scanId; putS " received="; putd scanBuf.Count; nl ()
                retireScan ()
                scanBuf.Clear()
                setStateAndMsg (scanAfter ()) "Scan timed out. Click Scan to retry."
            if deadlinePassed dhcpUntil then
                dhcpUntil <- deadlineNever
                manualDhcp <- false
                setStatusMsg (if radioAlive then "DHCP timed out. Click DHCP to refresh." else "No DHCP lease. Monitoring Ethernet.")

    if not (kIsNull scratch) then pageFreeK scratch

let private wifiMgrNetOnlyMain (net: NetEndpoint) =
    wifiMgrMain { Requests = 0L<sendendpoint>; Replies = 0L<recvendpoint>; Network = net; Device = -1 }

// ============================================================================
// Public launchers
// ============================================================================

let start (ports: WifiMgrPorts) : ProcIdentity =
    if not (prepare ()) then
        endpointCloseSend ports.Requests |> ignore
        endpointCloseRecv ports.Replies |> ignore
        netCloseEndpoint ports.Network
        0L<procidentity>
    else
        lockShm ()
        wrI32 offAdapter 1
        wrI32 offState StateIdle
        wrI32 offReady 0
        setStatusMsgLocked "Starting Wi-Fi manager..."
        bumpGenLocked ()
        unlockShm ()
        let hs = heapSize 2097152L<bytes>
        let pid =
            spawnWithEndpointWiring "wifi-mgr" 0 hs 0L<bytes> (fun child ->
                let tx = endpointMoveSend ports.Requests child false
                let rx = endpointMoveRecv ports.Replies child false
                let net = netMoveEndpoint ports.Network child false
                if int64 tx = 0L || int64 rx = 0L || not (netEndpointValid net) then None
                else Some { Requests = tx; Replies = rx; Network = net; Device = ports.Device }) wifiMgrMain
        if int64 pid = 0L then
            endpointCloseSend ports.Requests |> ignore
            endpointCloseRecv ports.Replies |> ignore
            netCloseEndpoint ports.Network
            lockShm ()
            wrI32 offAdapter -1
            updateLocked StateRadioFailed "Failed to start Wi-Fi manager" true
            unlockShm ()
        pid

let startNetOnly (net: NetEndpoint) : ProcIdentity =
    if not (prepare ()) then
        netCloseEndpoint net
        0L<procidentity>
    else
        lockShm ()
        wrI32 offAdapter 0
        wrI32 offState StateNoAdapter
        wrI32 offReady 0
        setStatusMsgLocked "No Wi-Fi adapter (monitoring Ethernet)"
        bumpGenLocked ()
        unlockShm ()
        let hs = heapSize 1048576L<bytes>
        let pid =
            spawnWithEndpointWiring "wifi-mgr" 0 hs 0L<bytes> (fun child ->
                let moved = netMoveEndpoint net child false
                if netEndpointValid moved then Some moved else None) wifiMgrNetOnlyMain
        if int64 pid = 0L then
            netCloseEndpoint net
            setStateAndMsg StateNoAdapter "Failed to spawn wifi-mgr"
        pid
