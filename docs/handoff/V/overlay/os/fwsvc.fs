[<AutoOpen>]
module Fwsvc

// ============================================================================
// Firmware service (track V): one proc serves firmware files from
// ESP:/firmware/<path> (Linux request_firmware layout, e.g.
// "i915/adlp_guc_70.bin"). Built on the storage stack (bdev + FAT32 reader).
//
// Protocol (kinds 0x0F01 / 0x0F80, see docs/globals-design.md):
//   client: msgAlloc a FwReq, post it on fwsvcRing () (locked: many writers);
//   service: validates the name, looks it up on every readable FAT32 volume
//   (GPT ESP first, then MBR / whole-disk FAT32), reads it into a fresh buf,
//   frees the request msg and posts a FwResp msg on the client's reply ring.
//   The reply's buf reference belongs to the client (it must bufRelease it);
//   the client msgReleases the reply.
// Nothing is cached in a GC heap: volume contexts and scratch are pages,
// file data lives only in the reply buf.
//
// Use fwClientOpen () once per proc, then fwLoad reply name timeoutUs.
// ============================================================================

// Message header (docs/globals-design.md): kind:16 | size:16 | hash:32.
// Written by hand until fsc's [<Message>] intrinsics exist (hash 0 = unset).
let FW_KIND_REQ = 0x0F01
let FW_KIND_RESP = 0x0F80
let fwHdr (kind: int) (size: int) = kind ||| (size <<< 16)

// FwReq: +0 hdr +8 reply ring +16 tag +24 deadline (TSC, 0 = none)
//        +32 name length +40 name bytes (FW_NAME_MAX, not NUL-terminated)
let FWQ_REPLY = 8
let FWQ_TAG = 16
let FWQ_DEADLINE = 24
let FWQ_NLEN = 32
let FWQ_NAME = 40
let FW_NAME_MAX = 128
let FWQ_SIZE = 40 + 128

// FwResp: +0 hdr +8 tag +16 status +24 bytes +32 buf handle (0 on error)
let FWR_TAG = 8
let FWR_STATUS = 16
let FWR_BYTES = 24
let FWR_BUF = 32
let FWR_SIZE = 40

// Status: 0 ok, negative = error (Linux errno values)
let FW_OK = 0
let FW_EIO = -5
let FW_ENOENT = -2           // no such file on any firmware volume
let FW_ENOMEM = -12
let FW_ENOESP = -19          // no readable FAT32 volume with a firmware/ dir
let FW_EINVAL = -22          // bad name
let FW_ETOOBIG = -27         // larger than FW_MAX_BYTES
let FW_ETIMEDOUT = -110      // deadline passed before the request was served

// One buf holds the file: bufs are at most 2 MiB today (M3 adds larger ones)
let FW_MAX_BYTES = 2097152
let FW_MAX_DEPTH = 8
let FW_COMP_MAX = 100

// ---------------------------------------------------------------------------
// Well-known request ring (scalar global, created on first use under a lock)
// ---------------------------------------------------------------------------
let mutable fwRing = 0
let mutable fwRingLock = 0      // lock word page (atomic xchg on +0)
let mutable fwPostLock = 0      // +8 of the same page: serialises writers

let fwLockInit () =
    if fwRingLock = 0 then
        let p = pageAllocContiguous 1
        if p <> 0 then
            memzero p 4096
            // publish once; a losing racer's page just leaks (boot-time, once)
            if fwRingLock = 0 then
                fwRingLock <- p
                fwPostLock <- p + 8

let fwsvcRing () =
    fwLockInit ()
    if fwRing = 0 && fwRingLock <> 0 then
        spinLock fwRingLock
        if fwRing = 0 then fwRing <- ringCreate 64
        spinUnlock fwRingLock
    fwRing

// ---------------------------------------------------------------------------
// Name validation: [A-Za-z0-9._+-] components separated by '/', no empty,
// "." or ".." component, no leading '/', bounded length and depth.
// Returns 1 if valid.
// ---------------------------------------------------------------------------
let fwNameChar (c: int) =
    if (c >= 97 && c <= 122) || (c >= 65 && c <= 90) || (c >= 48 && c <= 57) then 1
    elif c = 46 || c = 95 || c = 45 || c = 43 then 1
    else 0

let fwCompOk (p: int) (start: int) (len: int) =
    if len = 0 || len > FW_COMP_MAX then 0
    elif len = 1 && ptrRead8 (p + start) = 46 then 0
    elif len = 2 && ptrRead8 (p + start) = 46 && ptrRead8 (p + start + 1) = 46 then 0
    else 1

let fwNameValid (p: int) (n: int) =
    let mutable ok = if n > 0 && n <= FW_NAME_MAX then 1 else 0
    let mutable start = 0
    let mutable depth = 0
    let mutable i = 0
    while ok = 1 && i <= n do
        let c = if i < n then ptrRead8 (p + i) else 47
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

let fwLfnReset (s: int) = ptrWrite64 (s + S_LLEN) -1

let fwSfnSum (e: int) =
    let mutable sum = 0
    let mutable i = 0
    while i < 11 do
        sum <- ((((sum &&& 1) <<< 7) + (sum >>> 1)) + ptrRead8 (e + i)) &&& 0xFF
        i <- i + 1
    sum

// UTF-16 char k (0..12) of an LFN entry
let fwLfnOff (k: int) =
    if k < 5 then 1 + k * 2 elif k < 11 then 14 + (k - 5) * 2 else 28 + (k - 11) * 2

// Copy the 13 chars of one LFN entry to position base; a NUL / 0xFFFF pad
// ends the name (sets the length)
let fwLfnChars (s: int) (e: int) (base: int) =
    let mutable k = 0
    while k < 13 do
        let c = ptrRead16 (e + fwLfnOff k)
        if c = 0 || c = 0xFFFF then
            if base + k < ptrRead64 (s + S_LLEN) then ptrWrite64 (s + S_LLEN) (base + k)
        else ptrWrite8 (s + S_LCH + base + k) (if c < 128 then fwLower c else 0xFF)
        k <- k + 1

let fwLfnEntry (s: int) (e: int) =
    let ord = ptrRead8 e
    let seq = ord &&& 0x1F
    if (ord &&& 0x40) <> 0 then
        ptrWrite64 (s + S_LLEN) (seq * 13)
        ptrWrite64 (s + S_LSUM) (ptrRead8 (e + 13))
    if seq >= 1 && seq <= 20 && ptrRead64 (s + S_LLEN) >= 0 then fwLfnChars s e ((seq - 1) * 13)

let fwLfnMatch (s: int) (e: int) =
    let n = ptrRead64 (s + S_LLEN)
    if n <= 0 || n <> ptrRead64 (s + S_WLEN) || ptrRead64 (s + S_LSUM) <> fwSfnSum e then 0
    else
        let mutable ok = 1
        let mutable i = 0
        while i < n && ok = 1 do
            if ptrRead8 (s + S_LCH + i) <> ptrRead8 (s + S_WANT + i) then ok <- 0
            i <- i + 1
        ok

// 8.3 entry as lowercase "name.ext" compared with the wanted component
let fwSfnMatch (s: int) (e: int) =
    let tmp = s + S_LCH + 1024
    let mutable n = 0
    let mutable i = 0
    while i < 8 do
        let c = ptrRead8 (e + i)
        if c <> 32 then
            ptrWrite8 (tmp + n) (fwLower c)
            n <- n + 1
        i <- i + 1
    if ptrRead8 (e + 8) <> 32 then
        ptrWrite8 (tmp + n) 46
        n <- n + 1
    i <- 8
    while i < 11 do
        let c = ptrRead8 (e + i)
        if c <> 32 then
            ptrWrite8 (tmp + n) (fwLower c)
            n <- n + 1
        i <- i + 1
    if n <> ptrRead64 (s + S_WLEN) then 0
    else
        let mutable ok = 1
        let mutable j = 0
        while j < n && ok = 1 do
            if ptrRead8 (tmp + j) <> ptrRead8 (s + S_WANT + j) then ok <- 0
            j <- j + 1
        ok

// One short entry: 1 = match (FC_F* set)
let fwShortEntry (fc: int) (s: int) (e: int) =
    let hit = if fwLfnMatch s e = 1 then 1 else fwSfnMatch s e
    fwLfnReset s
    if hit = 1 then
        fcSet fc FC_FCLUS (((ptrRead16 (e + 20)) <<< 16) ||| ptrRead16 (e + 26))
        fcSet fc FC_FSIZE (ptrRead32 (e + 28))
        fcSet fc FC_FATTR (ptrRead8 (e + 11))
    hit

// Scan one directory sector: 1 found, 2 end of directory, 0 continue
let fwScanSec (fc: int) (s: int) (b: int) =
    let mutable r = 0
    let mutable o = 0
    while o < 512 && r = 0 do
        let e = b + o
        let b0 = ptrRead8 e
        let attr = ptrRead8 (e + 11)
        if b0 = 0 then r <- 2
        elif b0 = 0xE5 then fwLfnReset s
        elif (attr &&& 0x3F) = 0x0F then fwLfnEntry s e
        elif (attr &&& 0x08) <> 0 then fwLfnReset s
        else r <- fwShortEntry fc s e
        o <- o + 32
    r

let fwDirLookup (v: int) (fc: int) (s: int) (dirClus: int) =
    fwLfnReset s
    let r = dirSectors v fc dirClus (fun _ b -> fwScanSec fc s b)
    if r = 1 then 1 else 0

// Set the wanted component from name bytes [start, start+len)
let fwWantSet (s: int) (p: int) (start: int) (len: int) =
    let mutable i = 0
    while i < len do
        ptrWrite8 (s + S_WANT + i) (fwLower (ptrRead8 (p + start + i)))
        i <- i + 1
    ptrWrite64 (s + S_WLEN) len

// Resolve "firmware/<name>" on a volume. 1 = file found (FC_FCLUS/FSIZE).
let fwResolve (v: int) (fc: int) (s: int) (p: int) (n: int) =
    fwWantSet s (objAddr "firmware" + 16) 0 8
    let mutable ok = fwDirLookup v fc s (fvGet v FV_ROOT)
    if ok = 1 && (fcGet fc FC_FATTR &&& 0x10) = 0 then ok <- 0
    let mutable start = 0
    let mutable i = 0
    while ok = 1 && i <= n do
        if i = n || ptrRead8 (p + i) = 47 then
            fwWantSet s p start (i - start)
            let dir = fcGet fc FC_FCLUS
            ok <- fwDirLookup v fc s (if dir = 0 then fvGet v FV_ROOT else dir)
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

let fwMountKind (vt: int) (kind: int) =
    let mutable k = 0
    let mutable pi = partFind kind 0
    while pi >= 0 && ptrRead64 vt < FW_VOL_MAX do
        let fc = fcOpen pi
        let v = if fc <> 0 then fatMount pi fc else 0
        if v <> 0 then
            let c = ptrRead64 vt
            ptrWrite64 (vt + 16 + c * 16) v
            ptrWrite64 (vt + 24 + c * 16) fc
            ptrWrite64 vt (c + 1)
        k <- k + 1
        pi <- partFind kind k

let fwMountAll (vt: int) =
    fwMountKind vt PART_ESP
    fwMountKind vt PART_MBR_FAT
    fwMountKind vt PART_RAW_FAT

// Has the volume a firmware/ directory?
let fwVolHasDir (v: int) (fc: int) (s: int) =
    fwWantSet s (objAddr "firmware" + 16) 0 8
    if fwDirLookup v fc s (fvGet v FV_ROOT) = 1 && (fcGet fc FC_FATTR &&& 0x10) <> 0 then 1 else 0

// Read the found file into a new buf. Returns buf or a negative status.
let fwReadFile (v: int) (fc: int) =
    let clus = fcGet fc FC_FCLUS
    let size = fcGet fc FC_FSIZE
    if size > FW_MAX_BYTES then FW_ETOOBIG
    else
        let buf = bufAlloc (if size > 0 then size else 1)
        if buf = 0 then FW_ENOMEM
        else
            let dst = bufAddr buf
            let mutable off = 0
            let st =
                if size = 0 then 0
                else fatReadStream v fc clus size (fun a n ->
                        bdevCopy (dst + off) a n
                        off <- off + n)
            if st <> 0 then
                bufRelease buf
                FW_EIO
            else
                bufSetLen buf size
                buf

// Look a name up on all volumes. Returns buf (>0) or a negative status.
let fwFind (vt: int) (s: int) (p: int) (n: int) =
    let cnt = ptrRead64 vt
    let mutable r = FW_ENOESP
    let mutable i = 0
    while i < cnt && r < 0 do
        let v = ptrRead64 (vt + 16 + i * 16)
        let fc = ptrRead64 (vt + 24 + i * 16)
        if fwVolHasDir v fc s = 1 then
            if r = FW_ENOESP then r <- FW_ENOENT
            if fwResolve v fc s p n = 1 then r <- fwReadFile v fc
        i <- i + 1
    r

// ---------------------------------------------------------------------------
// Service process
// ---------------------------------------------------------------------------
let fwReply (q: int) (status: int) (bytes: int) (buf: int) =
    let p = msgPayload q
    let reply = ptrRead64 (p + FWQ_REPLY)
    let tag = ptrRead64 (p + FWQ_TAG)
    msgRelease q
    let m = msgAlloc FWR_SIZE
    if m = 0 || m >= (1 <<< 32) then
        if m <> 0 then msgRelease m
        if buf > 0 then bufRelease buf
    else
        let r = msgPayload m
        ptrWrite64 r (fwHdr FW_KIND_RESP FWR_SIZE)
        ptrWrite64 (r + FWR_TAG) tag
        ptrWrite64 (r + FWR_STATUS) status
        ptrWrite64 (r + FWR_BYTES) bytes
        ptrWrite64 (r + FWR_BUF) (if buf > 0 then buf else 0)
        if ringOwnerAlive reply = 1 && ringTryWriteWake reply m = 1 then ()
        else
            if buf > 0 then bufRelease buf
            msgRelease m

let fwPutName (p: int) (n: int) =
    let mutable i = 0
    while i < n do
        putc (ptrRead8 (p + i))
        i <- i + 1

let fwServeOne (vt: int) (s: int) (q: int) (noEsp: int) =
    let p = msgPayload q
    let n = ptrRead64 (p + FWQ_NLEN)
    let dl = ptrRead64 (p + FWQ_DEADLINE)
    if (ptrRead64 p &&& 0xFFFF) <> FW_KIND_REQ then fwReply q FW_EINVAL 0 0
    elif dl <> 0 && cpuRdtsc () > dl then fwReply q FW_ETIMEDOUT 0 0
    elif n < 1 || n > FW_NAME_MAX || fwNameValid (p + FWQ_NAME) n = 0 then fwReply q FW_EINVAL 0 0
    elif noEsp = 1 then fwReply q FW_ENOESP 0 0
    else
        let r = fwFind vt s (p + FWQ_NAME) n
        putS "[FW] "
        fwPutName (p + FWQ_NAME) n
        if r > 0 then
            putS " -> "
            putd (bufLen r)
            putS " bytes\n"
            fwReply q FW_OK (bufLen r) r
        else
            putS " -> status "
            putd r
            nl ()
            fwReply q r 0 0

let fwsvcProc (noDisks: int) =
    let ring = fwsvcRing ()
    let vt = pageAlloc ()
    let s = pageAlloc ()
    memzero vt 4096
    memzero s 4096
    // the storage manager registers partitions first (partScanDone);
    // requests queue in the ring meanwhile
    let idle = ringCreate 2
    while noDisks = 0 && partScanDone = 0 do
        let _ = bdevSyncFor (Recv idle) (10000 * bdevTscPerUs ())
        ()
    if noDisks = 0 then fwMountAll vt
    putS "[FW] firmware service ready, volumes="
    putd (ptrRead64 vt)
    nl ()
    let noEsp = if ptrRead64 vt = 0 then 1 else 0
    while 1 = 1 do
        let q = sync (Recv ring) 0
        if q > 0 then fwServeOne vt s q noEsp

// Self-test client: a known file (LFN, requested in different case), an
// absent one and an invalid name. Prints one "[FW] self-test" verdict line.
let fwSelfTest () =
    let reply = fwClientOpen ()
    let known = fwLoad reply "fsc-test/known-firmware_long.name.bin" 0
    let absent = fwLoad reply "fsc-test/absent.bin" 0
    let bad = fwLoad reply "fsc-test/../secret.bin" 0
    if known = FW_ENOESP || known = FW_ENOENT then
        putS "[FW] self-test SKIP (no firmware/fsc-test on any volume) status="
        putd known
        nl ()
    else
        let ok1 = if known > 0 then 1 else 0
        if ok1 = 1 then
            putS "[FW] known file size="
            putd (bufLen known)
            putS " crc="
            putx32 (crc32 (bufAddr known) (bufLen known))
            nl ()
        let pass = if ok1 = 1 && absent = FW_ENOENT && bad = FW_EINVAL then 1 else 0
        putS (if pass = 1 then "[FW] self-test PASS" else "[FW] self-test FAIL")
        putS " known="
        putd (if known > 0 then 0 else known)
        putS " absent="
        putd absent
        putS " invalid="
        putd bad
        nl ()
        if known > 0 then bufRelease known

// Kernel entry (after storageInit): spawn the service. Always runs, so
// clients get FW_ENOESP instead of waiting when there is no disk.
let fwsvcInit () =
    let _ = fwsvcRing ()
    let pid = spawn (fun () -> fwsvcProc (if bdevCount = 0 then 1 else 0))
    if bdevCount > 0 then
        let _ = spawn (fun () -> fwSelfTest ())
        ()
    pid

// ---------------------------------------------------------------------------
// Client side
// ---------------------------------------------------------------------------
// Per-proc reply ring (create once per client proc; the reply ring must be
// created by the proc that waits on it)
let fwClientOpen () = ringCreate 16

let mutable fwTagSeq = 0

// Request ESP:/firmware/<name>. Waits up to timeoutUs (0 = forever).
// Returns a buf handle (> 0; caller owns it: bufLen = file size, release
// with bufRelease) or a negative FW_* status.
let fwLoad (reply: int) (name: string) (timeoutUs: int) =
    let ring = fwsvcRing ()
    let n = ptrRead64 (objAddr name + 8)
    let q = msgAlloc FWQ_SIZE
    if ring = 0 || reply = 0 then FW_ENOMEM
    elif q = 0 then FW_ENOMEM
    elif q >= (1 <<< 32) || n > FW_NAME_MAX then
        msgRelease q
        (if n > FW_NAME_MAX then FW_EINVAL else FW_ENOMEM)
    else
        fwTagSeq <- fwTagSeq + 1
        let tag = (getMyPid () <<< 32) ||| (fwTagSeq &&& u32Mask)
        let tmo = timeoutUs * bdevTscPerUs ()
        let p = msgPayload q
        ptrWrite64 p (fwHdr FW_KIND_REQ FWQ_SIZE)
        ptrWrite64 (p + FWQ_REPLY) reply
        ptrWrite64 (p + FWQ_TAG) tag
        ptrWrite64 (p + FWQ_DEADLINE) (if timeoutUs > 0 then cpuRdtsc () + tmo else 0)
        ptrWrite64 (p + FWQ_NLEN) n
        bdevCopy (p + FWQ_NAME) (objAddr name + 16) n
        let mutable posted = 0
        while posted = 0 do
            spinLock fwPostLock
            posted <- ringTryWriteWake ring q
            spinUnlock fwPostLock
            if posted = 0 then yield_ ()
        let deadline = cpuRdtsc () + tmo
        let mutable result = FW_ETIMEDOUT
        let mutable fin = 0
        while fin = 0 do
            let left = deadline - cpuRdtsc ()
            let m =
                if timeoutUs = 0 then sync (Recv reply) 0
                elif left > 0 then bdevSyncFor (Recv reply) left
                else NOT_READY
            if m = NOT_READY then fin <- 1
            elif m > 0 then
                let r = msgPayload m
                let st = ptrRead64 (r + FWR_STATUS)
                let b = ptrRead64 (r + FWR_BUF)
                if ptrRead64 (r + FWR_TAG) = tag then
                    result <- if st = 0 && b > 0 then b else st
                    fin <- 1
                elif b > 0 then bufRelease b      // stale reply to a timed-out request
                msgRelease m
        result
