[<AutoOpen>]
module IntelDpAux

// ============================================================================
// Sink discovery (track J2): the DP AUX channel (native DPCD and
// I2C-over-AUX), the PCH GMBUS I2C engine for HDMI DDC, and EDID reading.
// AUX: i915 intel_dp_aux.c (g4x/skl AUX_CH_CTL), GMBUS: intel_gmbus.c.
// ============================================================================

// AUX_CH_CTL(port) = 0x64010 + 0x100 * aux channel; DATA1..5 follow.  On
// ADL-S/ADL-P the AUX channel index equals the port index we use.
let regAuxCtl (port: int) = 0x64010 + port * 0x100
let regAuxData (port: int) (i: int) = 0x64014 + port * 0x100 + i * 4

let auxSendBusy = IntelScanout.dpAuxCtlSendBusy
let auxDone = IntelScanout.dpAuxCtlDone
let auxTimeout = IntelScanout.dpAuxCtlTimeout
let auxRxError = IntelScanout.dpAuxCtlRxError

let mdTx : int[] = Array.zeroCreate 20
let mdRx : int[] = Array.zeroCreate 20
let mutable mdAuxErrors = 0

// AUX_CH_CTL for a send of `n` bytes: busy, clear done/errors (W1C), max
// timeout (3 << 26), size, SYNC_PULSE 32 and FW_SYNC_PULSE 18 (SKL+).
let mdAuxCtlVal (n: int) =
    auxSendBusy ||| auxDone ||| auxTimeout ||| (3 <<< 26) ||| auxRxError
    ||| (n <<< 20) ||| ((18 - 1) <<< 5) ||| (32 - 1)

// One raw transaction: mdTx[0..n) out, reply into mdRx; returns the reply
// length (>= 1, mdRx[0] = reply code) or -1 (timeout / receive error).
// Extra AUX_CH_CTL bits per port (DP_AUX_CH_CTL_TBT_IO for a TBT tunnel).
let mdAuxIo : int[] = Array.zeroCreate 9

let mdAuxRaw (port: int) (n: int) =
    if port < 0 || port >= mdAuxIo.Length || n < 1 || n > mdTx.Length then -1
    else
    let ctl = regAuxCtl port
    // Don't overwrite a firmware transaction or interpret stale DATA as
    // a reply after a failed send (intel_dp_aux_xfer).
    if intelRd (ctl * 1<regoff>) &&& auxSendBusy <> 0 then -1
    else
    let mutable w = 0
    while w < 5 do
        let mutable v = 0
        let mutable b = 0
        while b < 4 do
            let k = w * 4 + b
            let byte = if k < n then mdTx.[k] &&& 0xFF else 0
            v <- v ||| (byte <<< (24 - 8 * b))
            b <- b + 1
        intelWr ((regAuxData port w) * 1<regoff>) v
        w <- w + 1
    intelWr (ctl * 1<regoff>) ((mdAuxCtlVal n) ||| mdAuxIo.[port])
    let ok = mdWait ctl auxSendBusy 0 10000
    let st = intelRd (ctl * 1<regoff>)
    if ok = 0 || st &&& auxSendBusy <> 0 then -1
    else
    intelWr (ctl * 1<regoff>) st
    let len = IntelScanout.dpAuxDecodeCtlStatus st
    if len < 0 then -1
    else
    let mutable i = 0
    while i < len do
        let v = intelRd ((regAuxData port (i / 4)) * 1<regoff>)
        mdRx.[i] <- (v >>> (24 - 8 * (i % 4))) &&& 0xFF
        i <- i + 1
    len

// Header: request nibble + 20-bit address, then length-1 (if any).
let mdAuxHdr (req: int) (addr: int) (len: int) =
    mdTx.[0] <- (req <<< 4) ||| ((addr >>> 16) &&& 0xF)
    mdTx.[1] <- (addr >>> 8) &&& 0xFF
    mdTx.[2] <- addr &&& 0xFF
    mdTx.[3] <- len - 1

// Retry DEFERs (native 0x20, I2C 0x80) and transport/short-ACK errors like
// drm_dp_dpcd_access (32 tries total, 5 tries for transport/short-ACK errors)
// via shared IntelScanout.dpAuxClassifyReply.  Returns reply length (>= minRx) or -1.
let mdAuxXferMin (port: int) (n: int) (minRx: int) =
    if port < 0 || port >= mdAuxIo.Length || n < 1 || n > mdTx.Length || minRx < 1 || minRx > mdRx.Length then
        mdAuxErrors <- mdAuxErrors + 1
        -1
    else
    let mutable r = -2
    let mutable tries = 0
    while r = -2 && tries < 32 do
        let len = mdAuxRaw port n
        if len < 0 then
            delayUs 400
            if tries >= 4 then r <- -1
        else
            let cls = IntelScanout.dpAuxClassifyReply mdRx.[0] len minRx
            if cls = IntelScanout.dpAuxReplyDefer then delayUs 500
            elif cls = IntelScanout.dpAuxReplyNackOrErr then r <- -1
            elif cls = IntelScanout.dpAuxReplyShortAck then
                delayUs 400
                if tries >= 4 then r <- -1
            else r <- len
        tries <- tries + 1
    if r < 0 then
        mdAuxErrors <- mdAuxErrors + 1
        -1
    else r

let mdAuxXfer (port: int) (n: int) = mdAuxXferMin port n 1

// Native DPCD read of `len` (1..16) bytes into mdRx[1..]; returns bytes read.
let mdDpcdRead (port: int) (addr: int) (len: int) =
    if port < 0 || port >= mdAuxIo.Length || addr < 0 || addr > 0xFFFFF || len < 1 || len > 16 then -1
    else
    mdAuxHdr 9 addr len
    let r = mdAuxXferMin port 4 (len + 1)
    if r < 0 then -1 else gpuMin len (r - 1)

let mdDpcdRead1 (port: int) (addr: int) =
    let r = mdDpcdRead port addr 1
    if r >= 1 then mdRx.[1] else -1

// Native DPCD write of mdTx[4..4+len) (len in 1..16).
let mdDpcdWrite (port: int) (addr: int) (len: int) =
    if port < 0 || port >= mdAuxIo.Length || addr < 0 || addr > 0xFFFFF || len < 1 || len > 16 then -1
    else
    mdAuxHdr 8 addr len
    let r = mdAuxXfer port (4 + len)
    if r < 0 then -1 else len

let mdDpcdWrite1 (port: int) (addr: int) (v: int) =
    mdTx.[4] <- v
    mdDpcdWrite port addr 1

// ----------------------------------------------------------------------------
// EDID buffer: up to 8 blocks per output slot (bytes in an int array).
// ----------------------------------------------------------------------------
let mdEdidMax = 1024
let mdEdid : int[] = Array.zeroCreate (8 * 1024)
let mdEdidLen : int[] = Array.zeroCreate 8

let mdEdidAt (slot: int) (i: int) =
    if slot < 0 || slot >= mdEdidLen.Length || i < 0 || i >= mdEdidMax then 0
    else mdEdid.[slot * mdEdidMax + i]

// I2C-over-AUX: address-only write (MOT) to start, a 1-byte write of the
// offset/segment, reads of 16 bytes with MOT, then an address-only read
// without MOT to stop (drm_dp_i2c_xfer).
let mdI2cAddrOnly (port: int) (req: int) (addr: int) =
    if port < 0 || port >= mdAuxIo.Length || addr < 0 || addr > 0x7F then -1
    else
    mdTx.[0] <- (req &&& 0xF) <<< 4
    mdTx.[1] <- 0
    mdTx.[2] <- addr
    mdAuxXfer port 3

let mdI2cWrite1 (port: int) (addr: int) (v: int) =
    if port < 0 || port >= mdAuxIo.Length || addr < 0 || addr > 0x7F then -1
    elif mdI2cAddrOnly port 4 addr < 0 then -1
    else
    mdAuxHdr 4 addr 1
    mdTx.[4] <- v
    mdAuxXfer port 5

// Read one 128-byte block over I2C-over-AUX into the slot.
let mdAuxEdidBlock (port: int) (slot: int) (block: int) =
    if port < 0 || port >= mdAuxIo.Length || slot < 0 || slot >= mdEdidLen.Length || block < 0 || block >= 8 then 0
    else
    let seg = block / 2
    let mutable ok =
        if (seg = 0 || mdI2cWrite1 port 0x30 seg > 0) &&
           mdI2cWrite1 port 0x50 ((block % 2) * 128) > 0 && mdI2cAddrOnly port 5 0x50 > 0 then 1 else 0
    let mutable off = 0
    while ok = 1 && off < 128 do
        mdAuxHdr 5 0x50 16
        let r = mdAuxXferMin port 4 17
        if r <> 17 then ok <- 0
        else
            let mutable i = 0
            while i < 16 do
                mdEdid.[slot * mdEdidMax + block * 128 + off + i] <- mdRx.[1 + i]
                i <- i + 1
        off <- off + 16
    let _ = mdI2cAddrOnly port 1 0x50
    ok

// ----------------------------------------------------------------------------
// GMBUS (PCH): GMBUS0 pin/rate, GMBUS1 command, GMBUS2 status, GMBUS3 data.
// ----------------------------------------------------------------------------
let regGmbus0 = 0xC5100
let regGmbus1 = 0xC5104
let regGmbus2 = 0xC5108
let regGmbus3 = 0xC510C
let regGmbus4 = 0xC5110
let gmSwRdy = 1 <<< 30
let gmCycleWait = 1 <<< 25
let gmCycleIndex = 2 <<< 25
let gmCycleStop = 4 <<< 25
let gmHwWaitPhase = 1 <<< 14
let gmHwRdy = 1 <<< 11
let gmSatoer = 1 <<< 10
let gmActive = 1 <<< 9

let mdGmbusWaitRdy () =
    let mutable n = 0
    while (intelRd (regGmbus2 * 1<regoff>)) &&& (gmHwRdy ||| gmSatoer) = 0 && n < 50000 do
        delayUs 1
        n <- n + 1
    let st = intelRd (regGmbus2 * 1<regoff>)
    if st &&& gmSatoer <> 0 then -1 elif st &&& gmHwRdy <> 0 then 1 else 0

let mdGmbusStop () =
    intelWr (regGmbus1 * 1<regoff>) (gmSwRdy ||| gmCycleStop)
    let _ = mdWait regGmbus2 gmActive 0 10000
    intelWr (regGmbus1 * 1<regoff>) 0
    intelWr (regGmbus0 * 1<regoff>) 0

// Clear a NAK: SW_CLR_INT pulse (gmbus_xfer error path).
let mdGmbusClear () =
    intelWr (regGmbus1 * 1<regoff>) (1 <<< 31)
    intelWr (regGmbus1 * 1<regoff>) 0
    intelWr (regGmbus0 * 1<regoff>) 0

let mdGmbusWaitPhase () =
    let mutable n = 0
    while (intelRd (regGmbus2 * 1<regoff>)) &&& (gmHwWaitPhase ||| gmSatoer) = 0 && n < 10000 do
        delayUs 1
        n <- n + 1
    let st = intelRd (regGmbus2 * 1<regoff>)
    if st &&& gmSatoer <> 0 then -1 elif st &&& gmHwWaitPhase <> 0 then 1 else 0

// Write one byte to `addr` (segment pointer): data first, then the command.
let mdGmbusWrite1 (addr: int) (v: int) =
    if addr < 0 || addr > 0x7F then -1
    else
    intelWr (regGmbus3 * 1<regoff>) v
    intelWr (regGmbus1 * 1<regoff>) (gmSwRdy ||| gmCycleWait ||| (1 <<< 16) ||| (addr <<< 1))
    let r = mdGmbusWaitRdy ()
    if r <> 1 then r
    else mdGmbusWaitPhase ()

// Indexed read of 128 bytes from 0x50 at `index` into the slot.
let mdGmbusRead128 (slot: int) (dst: int) (index: int) =
    if slot < 0 || slot >= mdEdidLen.Length || dst < 0 || dst > mdEdidMax - 128 || index < 0 || index > 128 then 0
    else
    intelWr (regGmbus1 * 1<regoff>) (gmSwRdy ||| gmCycleIndex ||| gmCycleWait ||| (128 <<< 16) ||| (index <<< 8) ||| (0x50 <<< 1) ||| 1)
    let mutable ok = 1
    let mutable i = 0
    while ok = 1 && i < 128 do
        let r = mdGmbusWaitRdy ()
        if r <> 1 then ok <- 0
        else
            let v = intelRd (regGmbus3 * 1<regoff>)
            let mutable b = 0
            while b < 4 do
                mdEdid.[slot * mdEdidMax + dst + i + b] <- (v >>> (8 * b)) &&& 0xFF
                b <- b + 1
        i <- i + 4
    if ok = 1 && mdGmbusWaitPhase () <> 1 then ok <- 0
    ok

let mdGmbusEdidBlock (pin: int) (slot: int) (block: int) =
    if pin <= 0 || slot < 0 || slot >= mdEdidLen.Length || block < 0 || block >= 8 then 0
    else
    intelWr (regGmbus0 * 1<regoff>) pin
    let seg = block / 2
    let s = if seg > 0 then mdGmbusWrite1 0x30 seg else 1
    let ok = if s <> 1 then 0 else mdGmbusRead128 slot (block * 128) ((block % 2) * 128)
    if ok = 1 then mdGmbusStop () else mdGmbusClear ()
    ok

// ----------------------------------------------------------------------------
// EDID read with header/checksum validation; extensions as announced (max 7).
// ----------------------------------------------------------------------------
let mdEdidBlockOk (slot: int) (block: int) =
    if slot < 0 || slot >= mdEdidLen.Length || block < 0 || block >= 8 then 0
    else
    let mutable sum = 0
    let mutable i = 0
    while i < 128 do
        sum <- sum + mdEdidAt slot (block * 128 + i)
        i <- i + 1
    let mutable hdr = true
    if block = 0 then
        hdr <- mdEdidAt slot 0 = 0 && mdEdidAt slot 7 = 0
        for j = 1 to 6 do
            if mdEdidAt slot j <> 255 then hdr <- false
    if (sum &&& 0xFF) = 0 && hdr then 1 else 0

// via: 0 = AUX (port), 1 = GMBUS (pin)
let mdReadEdidBlock (via: int) (portOrPin: int) (slot: int) (block: int) =
    if slot < 0 || slot >= mdEdidLen.Length || block < 0 || block >= 8 then 0
    else
    let mutable ok = 0
    let mutable tries = 0
    while ok = 0 && tries < 2 do
        let r = if via = 0 then mdAuxEdidBlock portOrPin slot block else mdGmbusEdidBlock portOrPin slot block
        ok <- if r = 1 then mdEdidBlockOk slot block else 0
        tries <- tries + 1
    ok

let mdReadEdid (via: int) (portOrPin: int) (slot: int) =
    if slot < 0 || slot >= mdEdidLen.Length then 0
    else
    mdEdidLen.[slot] <- 0
    let ok = mdReadEdidBlock via portOrPin slot 0
    if ok = 0 then 0
    else
    let ext = gpuMin 7 (mdEdidAt slot 126)
    let mutable n = 1
    let mutable good = 1
    while good = 1 && n <= ext do
        good <- mdReadEdidBlock via portOrPin slot n
        if good = 1 then n <- n + 1
    mdEdidLen.[slot] <- n * 128
    n
