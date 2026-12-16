[<AutoOpen>]
module UsbClsTest

// ============================================================================
// Self-test of the xHCI class-request protocol (track W), off by default.
// fw_cfg opt/fsc/usbclstest=1: this proc claims USB mass storage
// (08/06/50, bulk-only transport) through usbClassRegisterIf and drives a
// QEMU usb-storage disk with raw BOT commands over the per-slot request
// ring, checking:
//   * match precedence: (08, 06, 50) beats the class-wide (08, any, any)
//     registration, and ATTACH carries the matched interface + key;
//   * BULK_OUT (op 16): one 128 KiB WRITE(10) data phase in one request,
//     split by the driver into chained TRBs at 64 KiB boundaries;
//   * BULK_IN (op 12): the READ(10) of the same sectors and both CSWs.
// The host side (scripts/test_os_usbcls.sh) also checks the disk image.
// Prints "[USBCLS] TEST PASS" / "[USBCLS] TEST FAIL".
// ============================================================================

let UCT_LBA = 100
let UCT_BYTES = 131072
let UCT_DATA_OFF = 0x3000

let mutable uctOn = 0
let mutable uctRing = 0          // (08, 06, 50) -> this proc
let mutable uctRingWide = 0      // (08, any, any): must stay empty
let mutable uctReply = 0
let mutable uctReq = 0
let mutable uctSlot = 0
let mutable uctActual = 0
let mutable uctTag = 1
let mutable uctIn = 0            // bulk IN dci
let mutable uctOut = 0           // bulk OUT dci
let mutable uctCmd : BufH = bufH 0
let mutable uctData : BufH = bufH 0
let mutable uctRd : BufH = bufH 0

// Test byte at offset i of the written range
let uctPat (i: int) = (i * 7 + (i >>> 9)) &&& 0xFF

let uctPost (m: int) =
    let mutable ok = 0
    let mutable tries = 0
    while ok = 0 && tries < 1000 do
        ok <- ringTryWriteWake uctReq m
        if ok = 0 then
            yield_ ()
            tries <- tries + 1
    ok

// One request, waited for; returns its status, bytes moved in uctActual
let uctCall (op: int) (dci: int) (len: int) (buf: BufH) (off: int) =
    let m = msgAlloc 72
    if m = 0 then -12
    else
        let p = msgPayload m
        ptrWrite64 p op
        ptrWrite64 (p + 8) ((uctSlot <<< 8) ||| dci)
        ptrWrite64 (p + 16) len
        ptrWrite64 (p + 24) 0
        ptrWrite64 (p + 32) (bufRaw buf)
        ptrWrite64 (p + 40) uctReply
        ptrWrite64 (p + 48) 0
        ptrWrite64 (p + 56) off
        ptrWrite64 (p + 64) 0
        if uctPost m = 0 then
            msgRelease m
            -11
        else
            let r = syncUs (Recv uctReply) 5000000
            if r = m then
                let st = ptrRead64 (p + 48)
                uctActual <- ptrRead64 (p + 24)
                msgRelease m
                st
            else
                if r > 0 then msgRelease r
                -110

let uctBe32 (k: KPtr) (off: int) (v: int) =
    kWr8 k (off * 1<bytes>) ((v >>> 24) &&& 0xFF)
    kWr8 k ((off + 1) * 1<bytes>) ((v >>> 16) &&& 0xFF)
    kWr8 k ((off + 2) * 1<bytes>) ((v >>> 8) &&& 0xFF)
    kWr8 k ((off + 3) * 1<bytes>) (v &&& 0xFF)

// CBW for READ(10) / WRITE(10) of `count` sectors at `lba` (BOT 5.1)
let uctCbw (opc: int) (lba: int) (count: int) (dirIn: int) =
    let k = bufAtK uctCmd 0 31
    let mutable i = 0
    while i < 31 do
        kWr8 k (i * 1<bytes>) 0
        i <- i + 1
    kWr32 k 0<bytes> 0x43425355                          // 'USBC'
    kWr32 k 4<bytes> uctTag
    kWr32 k 8<bytes> (count * 512)
    kWr8 k 12<bytes> (if dirIn = 1 then 0x80 else 0)
    kWr8 k 14<bytes> 10
    kWr8 k 15<bytes> opc
    uctBe32 k 17 lba
    kWr8 k 22<bytes> ((count >>> 8) &&& 0xFF)
    kWr8 k 23<bytes> (count &&& 0xFF)
    uctCall 16 uctOut 31 uctCmd 0

// CSW: 0 = good (signature, tag, status 0)
let uctCsw () =
    let st = uctCall 12 uctIn 13 uctCmd 512
    let k = bufAtK uctCmd 512 13
    let ok = st = 0 && uctActual = 13 && kRd32 k 0<bytes> = 0x53425355 && kRd32 k 4<bytes> = uctTag && kRd8 k 12<bytes> = 0
    uctTag <- uctTag + 1
    if ok then 0
    else
        putS "[USBCLS] bad CSW st="
        putd st
        putS " len="
        putd uctActual
        putS " status="
        putd (kRd8 k 12<bytes>)
        nl ()
        -1

let uctFill () =
    let k = bufAtK uctData UCT_DATA_OFF UCT_BYTES
    let mutable i = 0
    while i < UCT_BYTES do
        kWr8 k (i * 1<bytes>) (uctPat i)
        i <- i + 1

// Bytes of the read-back that differ from the pattern
let uctCompare () =
    let k = bufAtK uctRd 0 UCT_BYTES
    let mutable bad = 0
    let mutable i = 0
    while i < UCT_BYTES do
        if kRd8 k (i * 1<bytes>) <> uctPat i then bad <- bad + 1
        i <- i + 1
    bad

// TRBs the driver needs for the write (64 KiB boundaries in the buf)
let uctTrbs () =
    let a = int64 (bufAtK uctData UCT_DATA_OFF UCT_BYTES)
    let first = a / 65536L
    let last = (a + int64 UCT_BYTES - 1L) / 65536L
    int (last - first) + 1

// Bulk endpoints of interface 0 (alt 0) from the config descriptor
let uctEndpoints (cfg: BufH) (len: int) =
    let b = bufAtK cfg 0 len
    let mutable pos = 0
    while pos + 2 <= len do
        let dl = kRd8 b (pos * 1<bytes>)
        if dl < 2 then pos <- len
        else
            if kRd8 b ((pos + 1) * 1<bytes>) = 5 && (kRd8 b ((pos + 3) * 1<bytes>) &&& 3) = 2 then
                let ea = kRd8 b ((pos + 2) * 1<bytes>)
                if (ea &&& 0x80) <> 0 then uctIn <- (ea &&& 15) * 2 + 1
                else uctOut <- (ea &&& 15) * 2
            pos <- pos + dl

let uctVerdict (attachOk: bool) (w: int) (r: int) (bad: int) (stray: int) =
    let ok = attachOk && w = 0 && r = 0 && bad = 0 && stray = 0
    putS (if ok then "[USBCLS] TEST PASS" else "[USBCLS] TEST FAIL")
    putS " slot="
    putd uctSlot
    putS " bulkout="
    putd UCT_BYTES
    putS " trbs="
    putd (uctTrbs ())
    putS " write="
    putd w
    putS " read="
    putd r
    putS " badbytes="
    putd bad
    putS " widering="
    putd stray
    nl ()

// WRITE(10): CBW, one BULK_OUT of the whole data phase, CSW
let uctWrite () =
    let s1 = uctCbw 0x2A UCT_LBA (UCT_BYTES / 512) 0
    let s2 = if s1 = 0 then uctCall 16 uctOut UCT_BYTES uctData UCT_DATA_OFF else s1
    let moved = uctActual
    let s3 = if s2 = 0 then uctCsw () else s2
    putS "[USBCLS] write cbw="
    putd s1
    putS " out="
    putd s2
    putS " moved="
    putd moved
    putS " csw="
    putd s3
    nl ()
    if s3 = 0 && moved = UCT_BYTES then 0 else -1

// READ(10): CBW, 4 KiB BULK_INs (one TRB each), CSW
let uctRead () =
    let s1 = uctCbw 0x28 UCT_LBA (UCT_BYTES / 512) 1
    let mutable st = s1
    let mutable off = 0
    while st = 0 && off < UCT_BYTES do
        st <- uctCall 12 uctIn 4096 uctRd off
        if st = 0 && uctActual <> 4096 then st <- -71
        off <- off + 4096
    let s3 = if st = 0 then uctCsw () else st
    putS "[USBCLS] read cbw="
    putd s1
    putS " in="
    putd st
    putS " csw="
    putd s3
    nl ()
    s3

let uctAttach (m: int) =
    let p = msgPayload m
    uctSlot <- (ptrRead64 (p + 8) >>> 8) &&& 0x7F
    uctReq <- ptrRead64 (p + 40)
    let cfg = bufH (ptrRead64 (p + 32))
    let cfgLen = ptrRead64 (p + 24)
    let ifn = ptrRead64 (p + 56)
    let key = ptrRead64 (p + 64)
    putS "[USBCLS] attach slot="
    putd uctSlot
    putS " if="
    putd ifn
    putS " key="
    putx32 key
    nl ()
    uctEndpoints cfg cfgLen
    if bufRaw cfg <> 0 then bufRelease (bufRaw cfg)
    let attachOk = ifn = 0 && key = 0x500608 && uctIn <> 0 && uctOut <> 0
    uctCmd <- bufH (bufAlloc 4096)
    uctData <- bufH (bufAlloc (UCT_DATA_OFF + UCT_BYTES))
    uctRd <- bufH (bufAlloc UCT_BYTES)
    uctFill ()
    let w = uctWrite ()
    let r = if w = 0 then uctRead () else -1
    let bad = if r = 0 then uctCompare () else UCT_BYTES
    let stray = ringTryRead uctRingWide
    uctVerdict attachOk w r bad (if stray > 0 then 1 else 0)
    if stray > 0 then msgRelease stray

let rec uctLoop () =
    let m = sync (Recv uctRing) 0
    if m > 0 then
        if ptrRead64 (msgPayload m) = 1 then uctAttach m
        msgRelease m
    uctLoop ()

// Before xhciPciScan (claims mass storage only when the test is on)
let usbClsTestRegister () =
    if fwcfgFind "opt/fsc/usbclstest" <> 0 then
        uctOn <- 1
        uctRing <- ringCreate 8
        uctRingWide <- ringCreate 8
        uctReply <- ringCreate 8
        usbClassRegister 0x08 uctRingWide
        usbClassRegisterIf 0x08 0x06 0x50 uctRing
        putS "[USBCLS] test on: claiming 08/06/50\n"

// After usbStackStart
let usbClsTestStart () =
    if uctOn = 1 && xhciFound = 1 then
        let pid = spawnWith 65536 0 0 (fun () -> uctLoop ())
        putS "[USBCLS] test pid="
        putd pid
        nl ()
