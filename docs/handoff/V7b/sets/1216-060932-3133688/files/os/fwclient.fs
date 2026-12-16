[<AutoOpen>]
module FwClient

// ============================================================================
// Firmware service client (track V): protocol, request ring and fwLoad.
// Early in os/files.txt (right after proc.fs) so GPU/NIC/BT drivers that
// compile before the storage stack can load firmware. The service itself
// (lookup on the ESP, os/fwsvc.fs) comes after storage.fs.
//
// Use fwClientOpen () once per proc, then fwLoad reply name timeoutUs:
// a buf handle (> 0; bufLen = file size; caller bufReleases it) or a
// negative FW_* status. Files: ESP:/firmware/<path>, case-insensitive.
// ============================================================================

let fwCopyBytes (dst: int) (src: int) (len: int) =
    let mutable i = 0
    while i < len do
        ptrWrite8 (dst + i) (ptrRead8 (src + i))
        i <- i + 1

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
        let tag = (getMyPid () <<< 32) ||| (fwTagSeq &&& ((1 <<< 32) - 1))
        let tmo = timeoutUs * (if tscPerUs > 0 then tscPerUs else 3000)
        let p = msgPayload q
        ptrWrite64 p (fwHdr FW_KIND_REQ FWQ_SIZE)
        ptrWrite64 (p + FWQ_REPLY) reply
        ptrWrite64 (p + FWQ_TAG) tag
        ptrWrite64 (p + FWQ_DEADLINE) (if timeoutUs > 0 then cpuRdtsc () + tmo else 0)
        ptrWrite64 (p + FWQ_NLEN) n
        fwCopyBytes (p + FWQ_NAME) (objAddr name + 16) n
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
                elif left > 0 then sync (Recv reply) left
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
