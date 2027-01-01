[<AutoOpen>]
module Fwsvc

// ============================================================================
// Firmware service (track V): one proc serves firmware files from
// ESP:/firmware/<path> (Linux request_firmware layout, e.g.
// "i915/adlp_guc_70.bin"). Built on the storage stack (bdev + FAT32 reader).
//
// The storage composer sends read-only partition grants in GPT ESP, MBR
// then whole-disk FAT32 order. Each client sends a name on its protected
// endpoint and receives an owned firmware buffer or an error on its return
// endpoint. Volume state stays here, and file data lives in the reply buf.
// ============================================================================

// Name validation: [A-Za-z0-9._+-] components separated by '/', no empty,
// "." or ".." component, no leading '/', bounded length and depth.
// Returns 1 if valid.
// ---------------------------------------------------------------------------
let fwNameChar (c: int) =
    if (c >= 97 && c <= 122) || (c >= 65 && c <= 90) || (c >= 48 && c <= 57) then 1
    elif c = 46 || c = 95 || c = 45 || c = 43 then 1
    else 0

let fwCompOk (p: KPtr) (start: int) (len: int) =
    if len = 0 || len > FW_COMP_MAX then 0
    elif len = 1 && kRd8 p (start * 1<bytes>) = 46 then 0
    elif len = 2 && kRd8 p (start * 1<bytes>) = 46 && kRd8 p ((start + 1) * 1<bytes>) = 46 then 0
    else 1

let fwNameValid (p: KPtr) (n: int) =
    let mutable ok = if n > 0 && n <= int FW_NAME_MAX then 1 else 0
    let mutable start = 0
    let mutable depth = 0
    let mutable i = 0
    while ok = 1 && i <= n do
        let c = if i < n then kRd8 p (i * 1<bytes>) else 47
        if c = 47 then
            if fwCompOk p start (i - start) = 0 then ok <- 0
            depth <- depth + 1
            start <- i + 1
        elif fwNameChar c = 0 then ok <- 0
        i <- i + 1
    if depth > FW_MAX_DEPTH then 0 else ok

// ---------------------------------------------------------------------------
// LFN-aware, case-insensitive directory lookup (read-only)
// Scratch page S: +0 LFN length (-1 none) +8 LFN checksum +16 LFN chars
// (lowercased bytes, 0xFF = non-ASCII) +2048 wanted component (lowercased)
// +3000 its length
// ---------------------------------------------------------------------------
let S_LLEN = 0
let S_LSUM = 8
let S_LCH = 16
let S_WANT = 2048
let S_WLEN = 3000

let fwLower (c: int) = if c >= 65 && c <= 90 then c + 32 else c

let fwLfnReset (s: KPtr) = kWr64 s (S_LLEN * 1<bytes>) -1L

let fwSfnSum (e: KPtr) =
    let mutable sum = 0
    let mutable i = 0
    while i < 11 do
        sum <- ((((sum &&& 1) <<< 7) + (sum >>> 1)) + kRd8 e (i * 1<bytes>)) &&& 0xFF
        i <- i + 1
    sum

// UTF-16 char k (0..12) of an LFN entry
let fwLfnOff (k: int) =
    if k < 5 then 1 + k * 2 elif k < 11 then 14 + (k - 5) * 2 else 28 + (k - 11) * 2

// Copy the 13 chars of one LFN entry to position pos; a NUL / 0xFFFF pad
// ends the name (sets the length)
let fwLfnChars (s: KPtr) (e: KPtr) (pos: int) =
    let mutable k = 0
    while k < 13 do
        let c = kRd16 e (fwLfnOff k * 1<bytes>)
        if c = 0 || c = 0xFFFF then
            if int64 (pos + k) < kRd64 s (S_LLEN * 1<bytes>) then kWr64 s (S_LLEN * 1<bytes>) (int64 (pos + k))
        else kWr8 s ((S_LCH + pos + k) * 1<bytes>) (if c < 128 then fwLower c else 0xFF)
        k <- k + 1

let fwLfnEntry (s: KPtr) (e: KPtr) =
    let ord = kRd8 e 0<bytes>
    let seq = ord &&& 0x1F
    if (ord &&& 0x40) <> 0 then
        kWr64 s (S_LLEN * 1<bytes>) (int64 (seq * 13))
        kWr64 s (S_LSUM * 1<bytes>) (int64 (kRd8 e 13<bytes>))
    if seq >= 1 && seq <= 20 && kRd64 s (S_LLEN * 1<bytes>) >= 0L then fwLfnChars s e ((seq - 1) * 13)

let fwLfnMatch (s: KPtr) (e: KPtr) =
    let n = kRd64 s (S_LLEN * 1<bytes>)
    if n <= 0L || n <> kRd64 s (S_WLEN * 1<bytes>) || kRd64 s (S_LSUM * 1<bytes>) <> int64 (fwSfnSum e) then 0
    else
        let mutable ok = 1
        let mutable i = 0
        while int64 i < n && ok = 1 do
            if kRd8 s ((S_LCH + i) * 1<bytes>) <> kRd8 s ((S_WANT + i) * 1<bytes>) then ok <- 0
            i <- i + 1
        ok

// 8.3 entry as lowercase "name.ext" compared with the wanted component
let fwSfnMatch (s: KPtr) (e: KPtr) =
    let tmp = kAdd s ((S_LCH + 1024) * 1<bytes>)
    let mutable n = 0
    let mutable i = 0
    while i < 8 do
        let c = kRd8 e (i * 1<bytes>)
        if c <> 32 then
            kWr8 tmp (n * 1<bytes>) (fwLower c)
            n <- n + 1
        i <- i + 1
    if kRd8 e 8<bytes> <> 32 then
        kWr8 tmp (n * 1<bytes>) 46
        n <- n + 1
    i <- 8
    while i < 11 do
        let c = kRd8 e (i * 1<bytes>)
        if c <> 32 then
            kWr8 tmp (n * 1<bytes>) (fwLower c)
            n <- n + 1
        i <- i + 1
    if int64 n <> kRd64 s (S_WLEN * 1<bytes>) then 0
    else
        let mutable ok = 1
        let mutable j = 0
        while j < n && ok = 1 do
            if kRd8 tmp (j * 1<bytes>) <> kRd8 s ((S_WANT + j) * 1<bytes>) then ok <- 0
            j <- j + 1
        ok

// One short entry: 1 = match (FC_F* set)
let fwShortEntry (fc: KPtr) (s: KPtr) (e: KPtr) =
    let hit = if fwLfnMatch s e = 1 then 1 else fwSfnMatch s e
    fwLfnReset s
    if hit = 1 then
        fcSet fc FC_FCLUS ((kRd16 e 20<bytes> <<< 16) ||| kRd16 e 26<bytes>)
        fcSet64 fc FC_FSIZE (u32ToI64 (kRd32 e 28<bytes>))
        fcSet fc FC_FATTR (kRd8 e 11<bytes>)
    hit

// Scan one directory sector: 1 found, 2 end of directory, 0 continue
let fwScanSec (fc: KPtr) (s: KPtr) (b: KPtr) =
    let mutable r = 0
    let mutable o = 0
    while o < 512 && r = 0 do
        let e = kAdd b (o * 1<bytes>)
        let b0 = kRd8 e 0<bytes>
        let attr = kRd8 e 11<bytes>
        if b0 = 0 then r <- 2
        elif b0 = 0xE5 then fwLfnReset s
        elif (attr &&& 0x3F) = 0x0F then fwLfnEntry s e
        elif (attr &&& 0x08) <> 0 then fwLfnReset s
        else r <- fwShortEntry fc s e
        o <- o + 32
    r

let fwDirLookup (v: KPtr) (fc: KPtr) (s: KPtr) (dirClus: int) deadline =
    fwLfnReset s
    let r = dirSectors v fc dirClus (fun _ b -> if deadlinePassed deadline then 2 else fwScanSec fc s b)
    if r = 1 then 1 else 0

// Set the wanted component from name bytes [start, start+len)
let fwWantSet (s: KPtr) (p: KPtr) (start: int) (len: int) =
    let mutable i = 0
    while i < len do
        kWr8 s ((S_WANT + i) * 1<bytes>) (fwLower (kRd8 p ((start + i) * 1<bytes>)))
        i <- i + 1
    kWr64 s (S_WLEN * 1<bytes>) (int64 len)

let fwWantDir (s: KPtr) (name: string) =
    let mutable i = 0
    while i < name.Length do
        kWr8 s ((S_WANT + i) * 1<bytes>) (int name.[i])
        i <- i + 1
    kWr64 s (S_WLEN * 1<bytes>) (int64 name.Length)

let fwWantFirmware (s: KPtr) = fwWantDir s "firmware"

let private fwStartsWithDrivers (p: KPtr) (n: int) =
    n > 8 &&
    fwLower (kRd8 p 0<bytes>) = 100 && // d
    fwLower (kRd8 p 1<bytes>) = 114 && // r
    fwLower (kRd8 p 2<bytes>) = 105 && // i
    fwLower (kRd8 p 3<bytes>) = 118 && // v
    fwLower (kRd8 p 4<bytes>) = 101 && // e
    fwLower (kRd8 p 5<bytes>) = 114 && // r
    fwLower (kRd8 p 6<bytes>) = 115 && // s
    kRd8 p 7<bytes> = 47               // /

// Resolve a name starting from the firmware directory already found in FC.
let fwResolve (v: KPtr) (fc: KPtr) (s: KPtr) (p: KPtr) (n: int) deadline =
    let mutable ok = 1
    let mutable start = 0
    let mutable i = 0
    while ok = 1 && i <= n do
        if i = n || kRd8 p (i * 1<bytes>) = 47 then
            fwWantSet s p start (i - start)
            let dir = fcGet fc FC_FCLUS
            ok <- if dir < 2 then 0 else fwDirLookup v fc s dir deadline
            let isDir = if (fcGet fc FC_FATTR &&& 0x10) <> 0 then 1 else 0
            if ok = 1 && i < n && isDir = 0 then ok <- 0
            if ok = 1 && i = n && isDir = 1 then ok <- 0
            start <- i + 1
        i <- i + 1
    ok

// ---------------------------------------------------------------------------
// Firmware volumes: every readable FAT32 partition, GPT ESP first.
// Volume table page: +0 count, then (v, fc) pairs at +16 + i*16.
// ---------------------------------------------------------------------------
let FW_VOL_MAX = 8

let private fwMountAll (vt: KPtr) grants =
    let count = bdevReadGrantsCount grants
    let mutable i = 0
    let mutable mounted = 0
    while i < count && mounted < FW_VOL_MAX do
        let fc = fcOpenReadGrant grants i
        if not (kIsNull fc) then
            let v = fatMountReadOnly fc
            if kIsNull v then fcClose fc
            else
                kWrPtr vt ((16 + mounted * 16) * 1<bytes>) v
                kWrPtr vt ((24 + mounted * 16) * 1<bytes>) fc
                mounted <- mounted + 1
        i <- i + 1
    kWr64 vt 0<bytes> (int64 mounted)

let private fwMountMore (vt: KPtr) grants : int =
    let start = int (kRd64 vt 0<bytes>)
    let count = bdevReadGrantsCount grants
    let mutable i = 0
    let mutable mounted = start
    while i < count && mounted < FW_VOL_MAX do
        let fc = fcOpenReadGrant grants i
        if not (kIsNull fc) then
            let v = fatMountReadOnly fc
            if kIsNull v then fcClose fc
            else
                kWrPtr vt ((16 + mounted * 16) * 1<bytes>) v
                kWrPtr vt ((24 + mounted * 16) * 1<bytes>) fc
                mounted <- mounted + 1
        i <- i + 1
    kWr64 vt 0<bytes> (int64 mounted)
    mounted - start

// Has the volume a named root directory (firmware/ or drivers/)?
let fwVolHasRootDir (v: KPtr) (fc: KPtr) (s: KPtr) (dirName: string) deadline =
    fwWantDir s dirName
    fwDirLookup v fc s (fvGet v FV_ROOT) deadline = 1 && (fcGet fc FC_FATTR &&& 0x10) <> 0

let fwVolHasDir (v: KPtr) (fc: KPtr) (s: KPtr) deadline =
    fwVolHasRootDir v fc s "firmware" deadline

// Read the found file into a new buf. Returns buf or a negative status.
let fwReadFile (v: KPtr) (fc: KPtr) =
    let clus = fcGet fc FC_FCLUS
    let size64 = fcGet64 fc FC_FSIZE
    if size64 > int64 FW_MAX_BYTES then FW_ETOOBIG
    else
        let size = int size64
        let req = if size > 0 then size else 1
        let buf0 = bufAllocFrameTry req
        let buf = if buf0 <> 0 then buf0 else bufAlloc req
        if buf = 0 then
            putS "[FW] alloc failed size="
            putd size
            nl ()
            FW_ENOMEM
        else
            let contig = bufIsContig buf = 1
            let dstContig = if contig then bufAddrK (bufH buf) else kptrNull
            let mutable off = 0
            let mutable copyFail = false
            let st =
                if size = 0 then 0
                else fatReadStream v fc clus size64 (fun a n ->
                        if not copyFail then
                            if contig then
                                kCopy (kAdd dstContig (off * 1<bytes>)) a (n * 1<bytes>)
                                off <- off + n
                            else
                                let mutable rem = n
                                let mutable srcOff = 0
                                while rem > 0 && not copyFail do
                                    let span = bufSpan buf off
                                    let take = if span < rem then span else rem
                                    if take <= 0 then
                                        copyFail <- true
                                    else
                                        let dst = bufAtPtr buf off take
                                        if kIsNull dst then
                                            copyFail <- true
                                        else
                                            kCopy dst (kAdd a (srcOff * 1<bytes>)) (take * 1<bytes>)
                                            off <- off + take
                                            srcOff <- srcOff + take
                                            rem <- rem - take)
            if st <> 0 || copyFail then
                putS "[FW] read failed st="
                putd st
                putS " copyFail="
                putd (if copyFail then 1 else 0)
                putS " off="
                putd off
                putS "/"
                putd size
                putS " contig="
                putd (if contig then 1 else 0)
                nl ()
                bufRelease buf
                FW_EIO
            else
                bufSetLen buf size
                buf

// Look a name up on all volumes. Paths beginning with "drivers/" resolve under
// ESP:/drivers/<subpath>; all other paths resolve under ESP:/firmware/<path>.
// Per-client allowlists in fwServeOne enforce strict namespace attenuation.
// Returns buf (>0) or a negative status.
let fwFind (vt: KPtr) (s: KPtr) (p: KPtr) (n: int) deadline =
    let isDrv = fwStartsWithDrivers p n
    let rootDir = if isDrv then "drivers" else "firmware"
    let subP = if isDrv then kAdd p 8<bytes> else p
    let subN = if isDrv then n - 8 else n
    let cnt = int (kRd64 vt 0<bytes>)
    let mutable r = FW_ENOESP
    let mutable i = 0
    while i < cnt && r < 0 && not (deadlinePassed deadline) do
        let v = kRdPtr vt ((16 + i * 16) * 1<bytes>)
        let fc = kRdPtr vt ((24 + i * 16) * 1<bytes>)
        if fwVolHasRootDir v fc s rootDir deadline then
            if r = FW_ENOESP then r <- FW_ENOENT
            if fwResolve v fc s subP subN deadline = 1 then r <- fwReadFile v fc
        i <- i + 1
    r

// ---------------------------------------------------------------------------
// Service process
// ---------------------------------------------------------------------------
let private fwPutName (p: KPtr) (n: int) =
    for i in 0 .. n - 1 do putc (kRd8 p (i * 1<bytes>))

let private fwAllowed (allowed: string[]) (name: KPtr) n =
    let mutable i = 0
    let mutable found = false
    while not found && i < allowed.Length do
        let candidate = allowed.[i]
        if candidate.Length = n then
            found <- true
            let mutable j = 0
            while found && j < n do
                found <- fwLower (int candidate.[j]) = fwLower (kRd8 name (j * 1<bytes>))
                j <- j + 1
        i <- i + 1
    found

let private fwServeOne vt s allowed q deadline usbPending =
    let n = bufLen q
    if n <= 0 || n > int FW_NAME_MAX || bufIsContig q <> 1 then FW_EINVAL
    else
        // The sender may retain a shared reference. Authorize and open the
        // same private copy, including after a deferred USB mount.
        let name = kAdd s 3072<bytes>
        kCopy name (bufAddrPtr q) (n * 1<bytes>)
        if deadlinePassed deadline then FW_ETIMEDOUT
        elif fwNameValid name n = 0 then FW_EINVAL
        elif not (fwAllowed allowed name n) then FW_EACCES
        else
            let r = fwFind vt s name n deadline
            if deadlinePassed deadline then
                if r > 0 then bufRelease r
                FW_ETIMEDOUT
            elif usbPending && (r = FW_ENOENT || r = FW_ENOESP) then FW_ENOESP
            else
                logEvent (if r > 0 then 2 else 4) 401
                putS "[FW] "
                fwPutName name n
                if r > 0 then
                    putS " -> "
                    putd (bufLen r)
                    putS " bytes\n"
                else
                    putS " -> status "
                    putd r
                    if r = FW_ENOENT then putS " file not found"
                    elif r = FW_ENOESP then putS " no firmware volume"
                    elif r = FW_EIO then putS " read failure"
                    elif r = FW_ENOMEM then putS " out of memory"
                    elif r = FW_ETOOBIG then putS " image too large"
                    nl ()
                r

let private fwsvcProc (scan: RecvEndpoint, usbScans: RecvEndpoint[], clients: (FwServicePort * string[])[]) =
    bufCapStrict ()
    let vt = pageAllocK ()
    let s = pageAllocK ()
    if kIsNull vt || kIsNull s then kernelPanic "fwsvc: no memory"
    let grants = bdevReadGrantsRecv scan
    fwMountAll vt grants
    bdevReadGrantsRelease grants
    putS "[FW] firmware service ready, volumes="
    putd (int (kRd64 vt 0<bytes>))
    nl ()

    let mutable selected = 0
    let mutable first = 0
    let usbBase = clients.Length
    let usbCount = usbScans.Length
    let mutable usbPending = usbCount
    let events = Array.zeroCreate<Event> (usbBase + usbCount)
    // Only requests deferred for USB enumeration hold references here.
    let pending = Array.zeroCreate<struct (int * int * Deadline)> clients.Length
    for i in 0 .. clients.Length - 1 do
        let port, _ = clients.[i]
        events.[i] <- Wrap(fwRequestEvent port, fun q -> selected <- i; q)
    for u in 0 .. usbCount - 1 do
        let idx = usbBase + u
        events.[idx] <- Wrap(endpointRecvEvent usbScans.[u], fun q -> selected <- idx; q)
    let combine () =
        let mutable result = Never
        for i in events.Length - 1 .. -1 .. 0 do
            result <- Choose(events.[i], result)
        result
    let mutable wait = combine ()
    let mutable live = clients.Length
    let mutable due = deadlineNever
    let serve i reader query expires =
        let port, allowed = clients.[i]
        let result = fwServeOne vt s allowed query expires (usbPending > 0)
        if usbPending > 0 && result = FW_ENOESP then
            pending.[i] <- struct (query, reader, expires)
            due <- deadlineEarliest due expires
        else
            pending.[i] <- struct (0, 0, deadlineNever)
            bufRelease query
            fwRespond port reader result
    while live > 0 do
        let mutable q = NOT_READY
        let mutable i = 0
        // Fair ready pass before blocking on all live clients and scans.
        while q = NOT_READY && i < events.Length do
            q <- trySync events.[(first + i) % events.Length]
            i <- i + 1
        if q = NOT_READY then q <- syncUntil wait due
        let mutable changed = false
        if q <> NOT_READY then first <- (selected + 1) % events.Length
        if q = NOT_READY then ()
        elif selected >= usbBase then
            let u = selected - usbBase
            if q = ENDPOINT_CLOSED then
                endpointCloseRecv usbScans.[u] |> ignore
                events.[selected] <- Never
                usbPending <- usbPending - 1
                changed <- usbPending = 0
                wait <- combine ()
            elif q > 0 then
                let usbGrants = bdevReadGrantsTake usbScans.[u] q
                let added = fwMountMore vt usbGrants
                bdevReadGrantsRelease usbGrants
                putS "[FW] mounted USB firmware volume(s)="
                putd added
                putS " total="
                putd (int (kRd64 vt 0<bytes>))
                nl ()
                events.[selected] <- Never
                usbPending <- usbPending - 1
                changed <- added > 0 || usbPending = 0
                wait <- combine ()
        else
            let port, _ = clients.[selected]
            let struct (old, _, _) = pending.[selected]
            if old <> 0 then bufRelease old
            pending.[selected] <- struct (0, 0, deadlineNever)
            if q = ENDPOINT_CLOSED then
                fwCloseService port
                events.[selected] <- Never
                wait <- combine ()
                live <- live - 1
            elif q >= 0 then
                let reader = fwRequestSender port
                match fwReadRequest port q with
                | Some struct (expires, name) -> serve selected reader name expires
                | None -> fwRespond port reader FW_EINVAL
        if changed || deadlinePassed due then
            due <- deadlineNever
            for j in 0 .. clients.Length - 1 do
                let struct (grant, reader, expires) = pending.[j]
                if grant <> 0 then
                    if changed || deadlinePassed expires then serve j reader grant expires
                    else due <- deadlineEarliest due expires
    let count = int (kRd64 vt 0<bytes>)
    for i in 0 .. count - 1 do
        pageFreeK (kRdPtr vt ((16 + i * 16) * 1<bytes>))
        fcClose (kRdPtr vt ((24 + i * 16) * 1<bytes>))
    pageFreeK s
    pageFreeK vt

// Install the provider before storage starts. Requests can queue on each
// connection independently while storage enumerates and publishes its grants.
let fwsvcStart (clients: (FwServicePort * string[])[]) (usbCount: int) =
    let struct (ctl, tx, rx) = endpointCreate 2
    if ctl = 0L<endpointctl> then kernelPanic "firmware storage link"
    let utxs = Array.zeroCreate<SendEndpoint> usbCount
    let urxs = Array.zeroCreate<RecvEndpoint> usbCount
    for u in 0 .. usbCount - 1 do
        let struct (uctl, utx, urx) = endpointCreate 2
        if uctl = 0L<endpointctl> then kernelPanic "firmware usb storage link"
        utxs.[u] <- utx
        urxs.[u] <- urx
    let identity =
        spawnWithEndpointWiring "fwsvc" 0 (heapSize 1048576L<bytes>) 0L<bytes>
            (fun child ->
                let scan = endpointMoveRecv rx child false
                let usbScans = Array.zeroCreate<RecvEndpoint> usbCount
                let service = Array.zeroCreate<FwServicePort * string[]> clients.Length
                let mutable ok = scan <> 0L<recvendpoint>
                let mutable u = 0
                while ok && u < usbCount do
                    let movedU = endpointMoveRecv urxs.[u] child false
                    if movedU = 0L<recvendpoint> then ok <- false
                    else usbScans.[u] <- movedU
                    u <- u + 1
                let mutable i = 0
                while ok && i < clients.Length do
                    let port, names = clients.[i]
                    match fwMoveService port child with
                    | Some moved -> service.[i] <- (moved, names)
                    | None -> ok <- false
                    i <- i + 1
                if ok then Some (scan, usbScans, service) else None) fwsvcProc
    if identity = 0L<procidentity> then kernelPanic "firmware service spawn"
    struct (tx, utxs)

let private fwFixture = "fsc-test/known-firmware_long.name.bin"
let private fwAbsentFixture = "fsc-test/absent.bin"
let fwSelfTestNames () = [| fwFixture; fwAbsentFixture |]

let private fwTestPeer (port: FwPort, result: SendEndpoint, done_: RecvEndpoint) =
    bufCapStrict ()
    let h = fwLoad (fwClientOpen port) fwFixture 5000000
    let n = if h > 0 then bufLen h else 0
    let crc = if h > 0 then int (Mem.crc32 (bufAddrK (bufH h)) (n * 1<bytes>)) else 0
    endpointTrySend4 result 0 h n crc |> ignore
    syncUntil (endpointRecvEvent done_) (deadlineInUs 5000000L<us>) |> ignore
    if h > 0 then bufRelease h

let private fwSelfTest (port: FwPort, foreign: FwPort, peer: RecvEndpoint, done_: SendEndpoint) =
    bufCapStrict ()
    let client = fwClientOpen port
    let known = fwLoad client fwFixture 5000000
    let ready = syncUntil (endpointRecvEvent peer) (deadlineInUs 5000000L<us>)
    let struct (ok, other, size, crc) = endpointTryRead3 peer
    let foreignLoad = fwLoad (fwClientOpen foreign) fwFixture 5000000
    let absentPort = fwLoad (fwClientOpen fwNoPort) fwFixture 5000000
    let denied =
        if other <= 0 then true
        elif bufTakeFrom other (endpointSenderForRecv peer) = 0 then true
        else
            bufRelease other
            false
    endpointTrySend done_ 1 |> ignore
    let disconnected = syncUntil (endpointRecvEvent peer) (deadlineInUs 5000000L<us>) = ENDPOINT_CLOSED
    let absent = fwLoad client fwAbsentFixture 5000000
    let bad = fwLoad client "fsc-test/../secret.bin" 5000000
    let wrongScope = fwLoad client "fsc-test/other.bin" 5000000
    let isolated = disconnected && foreignLoad = FW_ENOTCONN && absentPort = FW_ENOTCONN && denied && wrongScope = FW_EACCES
    if ok = 1 && ready = 0 && isolated && (known = FW_ENOESP || known = FW_ENOENT) && other = known then
        putS "[FW] self-test SKIP (no firmware/fsc-test on any volume) status="
        putd known
        nl ()
    else
        let ownCrc =
            if known <= 0 then 0
            else
                let n = bufLen known
                let digest = Mem.crc32 (bufAddrK (bufH known)) (n * 1<bytes>)
                putS "[FW] known file size="
                putd n
                putS " crc="
                putx32 digest
                nl ()
                int digest
        let pass = ok = 1 && ready = 0 && isolated && known > 0 && other > 0 && known <> other
                   && size = bufLen known && crc = ownCrc && absent = FW_ENOENT && bad = FW_EINVAL
        if pass then putS "[FW] two clients loaded independently; foreign connection and buffer rejected\n"
        putS (if pass then "[FW] self-test PASS" else "[FW] self-test FAIL")
        putS " known="
        putd (if known > 0 then 0 else known)
        putS " absent="
        putd absent
        putS " invalid="
        putd bad
        nl ()
        if known > 0 then bufRelease known

let fwSelfTestStart (primary: FwPort) (secondary: FwPort) =
    let struct (ctl, report, peer) = endpointCreate 8
    let struct (ackCtl, done_, ack) = endpointCreate 2
    if ctl = 0L<endpointctl> || ackCtl = 0L<endpointctl> then kernelPanic "firmware test links"
    let mutable foreign = fwNoPort
    let p2 =
        spawnWithEndpointWiring "fwtest-peer" 0 (heapSize 1048576L<bytes>) 0L<bytes>
            (fun child ->
                match fwMovePort secondary child false with
                | None -> None
                | Some port ->
                    let tx = endpointMoveSend report child false
                    let rx = endpointMoveRecv ack child false
                    if tx = 0L<sendendpoint> || rx = 0L<recvendpoint> then None
                    else
                        foreign <- port
                        Some (port, tx, rx)) fwTestPeer
    let p1 =
        spawnWithEndpointWiring "fwselftest" 0 (heapSize 1048576L<bytes>) 0L<bytes>
            (fun child ->
                match fwMovePort primary child false with
                | None -> None
                | Some port ->
                    let tx = endpointMoveSend done_ child false
                    let rx = endpointMoveRecv peer child false
                    if tx = 0L<sendendpoint> || rx = 0L<recvendpoint> then None
                    else Some (port, foreign, rx, tx)) fwSelfTest
    if p1 = 0L<procidentity> || p2 = 0L<procidentity> then kernelPanic "firmware test spawn"
