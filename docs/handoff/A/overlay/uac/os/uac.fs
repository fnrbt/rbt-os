[<AutoOpen>]
module Uac

// ============================================================================
// USB Audio Class 2 driver (track A)
// ============================================================================
// One process (uacProc) for a USB audio function: a headset / dock audio
// interface (UAC2, adaptive iso OUT playback, iso IN capture, terminal
// connector controls for the jacks). It never touches the xHCI controller:
//   * xHCI driver -> uacClassRing: ATTACH / DETACH for devices whose first
//     claimed interface is audio (class 0x01, usbClassRegister);
//   * uac -> the slot's request ring: CTRL / SET_INTERFACE / ISO_OUT /
//     ISO_IN / INTR_IN / EP_STOP (xhci.fs class requests); completions on
//     uacReply.
// Client side: the same audio interface as the HD Audio driver (hda.fs),
// one instance per driver: rings uacCtl/uacAck/uacStat/uacEvents and per
// stream s (0 playback, 1 capture) uacFillRing s / uacDoneRing s; periods of
// UAC_PERIOD bytes S16_LE stereo 48 kHz; commands start/drain/stop/status |
// stream; status bufs of 64-bit AS_* fields (same indices as hda.fs).
// The device side runs at 48 kHz 16 bit: stereo playback; capture with the
// device's channel count (a mono mic is duplicated to both channels).
// Self-test (opt/fsc/uactest=0 turns it off): uacTestProc plays the
// pcmpat pattern (L = 3n + 0x1234, R = L ^ 0x5A5A; the model checks every
// frame) and records the mic (the model sends the same pattern), then
// prints "[UAC] TEST PASS" / "[UAC] TEST FAIL".
// ============================================================================

let UAC_OP_CTRL = 10
let UAC_OP_SETIF = 11
let UAC_OP_INTR = 13
let UAC_OP_ISO_IN = 14
let UAC_OP_STOP = 15
let UAC_OP_ISO_OUT = 16

// client interface (values as hda.fs's audio interface)
let UAC_PERIOD = 4096             // bytes: 1024 frames S16_LE stereo
let UAC_CMD_START = 0x100
let UAC_CMD_DRAIN = 0x200
let UAC_CMD_STOP = 0x300
let UAC_CMD_STATUS = 0x400
let UAC_EV_JACK = 0x1000
let UAS_OUT = 0
let UAS_IN = 1
let UAS_HP = 4
let UAS_JACK_EVENTS = 5
let UAS_FRAMES = 6
let UAS_UNDERRUNS = 7
let UAS_OVERRUNS = 8
let UAS_MIC = 24                  // UAC only: mic connector plugged
let UAS_RATE = 25                 // UAC only: device clock (Hz)
let UAS_ERRORS = 26               // UAC only: failed transfers
let UAS_FIELDS = 32

let mutable uacClassRing = 0
let mutable uacReply = 0
let mutable uacCtl = 0
let mutable uacAck = 0
let mutable uacStat = 0
let mutable uacEvents = 0
let mutable uacFill0 = 0
let mutable uacFill1 = 0
let mutable uacDone0 = 0
let mutable uacDone1 = 0
let uacFillRing (s: int) = if s = 0 then uacFill0 else uacFill1
let uacDoneRing (s: int) = if s = 0 then uacDone0 else uacDone1
let mutable uacPid = 0
let mutable uacTestPid = 0
let mutable uacTrace = 0
let mutable uacSelfTest = 1

// --- the device (one at a time) ---
let mutable uacSlot = 0
let mutable uacReq = 0
let mutable uacCfg = 0
let mutable uacCfgLen = 0
let mutable uacIo = 0
let mutable uacGone = 1
let mutable uacAcIf = -1
let mutable uacIntDci = 0
let mutable uacIntBuf = 0
let mutable uacIntMsg = 0

// entities (UAC2 4.7.2): up to 16 of each
let uacClkId : int[] = Array.zeroCreate 16
let mutable uacClkN = 0
let uacTermId : int[] = Array.zeroCreate 16
let uacTermType : int[] = Array.zeroCreate 16
let uacTermIn : int[] = Array.zeroCreate 16        // 1 input terminal, 0 output
let uacTermClk : int[] = Array.zeroCreate 16
let uacTermSrc : int[] = Array.zeroCreate 16       // OT: bSourceID
let uacTermConn : int[] = Array.zeroCreate 16      // connector control present
let uacTermPlug : int[] = Array.zeroCreate 16
let mutable uacTermN = 0
let uacFuId : int[] = Array.zeroCreate 16
let uacFuSrc : int[] = Array.zeroCreate 16
let uacFuCh : int[] = Array.zeroCreate 16          // channels (bmaControls - 1)
let uacFuCtl : int[] = Array.zeroCreate 144        // fu * 9 + ch
let mutable uacFuN = 0

// streaming: s = 0 playback (OUT, linked to a USB-streaming IT), 1 capture
let uacSIf : int[] = Array.zeroCreate 2
let uacSAlt : int[] = Array.zeroCreate 2
let uacSEp : int[] = Array.zeroCreate 2
let uacSMaxp : int[] = Array.zeroCreate 2
let uacSCh : int[] = Array.zeroCreate 2
let uacSTerm : int[] = Array.zeroCreate 2
let uacSClk : int[] = Array.zeroCreate 2
let uacSOk : int[] = Array.zeroCreate 2
// parser state
let mutable uacPIf = 0
let mutable uacPAlt = 0
let mutable uacPCls = 0
let mutable uacPSub = 0
let mutable uacPLink = 0
let mutable uacPCh = 0
let mutable uacPSlot = 0
let mutable uacPBits = 0

// status
let mutable uacHp = 0
let mutable uacMic = 0
let mutable uacJackEvents = 0
let mutable uacRate = 0
let mutable uacErrors = 0
let uacFrames : int[] = Array.zeroCreate 2
let uacUnder : int[] = Array.zeroCreate 2
let uacOver : int[] = Array.zeroCreate 2

let uacLe16 (a: KPtr) (o: int) = kRd8 a o ||| (kRd8 a (o + 1) <<< 8)
let uacLe32 (a: KPtr) (o: int) = uacLe16 a o ||| (uacLe16 a (o + 2) <<< 16)

// ---------------------------------------------------------------------------
// Requests to the xHCI driver
// ---------------------------------------------------------------------------
let uacPost (m: int) =
    let mutable ok = 0
    let mutable tries = 0
    while ok = 0 && tries < 1000 do
        ok <- ringTryWriteWake uacReq m
        if ok = 0 then
            yield_ ()
            tries <- tries + 1
    ok

// msg payload as a KPtr (until M6's MsgH gives msgPayload : MsgH -> KPtr)
let uacMsgK (m: int) : KPtr = kptrOf (int64 (msgPayload m))

// +16 is a 64-bit field (CTRL: the 8-byte setup packet)
let uacFillReq (m: int) (op: int) (dci: int) (a16: int64) (a24: int) (buf: int) (off: int) (a64: int) =
    msgWriteI64 m 0 op
    msgWriteI64 m 8 ((uacSlot <<< 8) ||| dci)
    kWr64 (uacMsgK m) 16 a16
    msgWriteI64 m 24 a24
    msgWriteI64 m 32 buf
    msgWriteI64 m 40 uacReply
    msgWriteI64 m 48 0
    msgWriteI64 m 56 off
    msgWriteI64 m 64 a64

let uacNewReq (op: int) (dci: int) (a16: int64) (a24: int) (buf: int) (off: int) (a64: int) =
    let m = msgAlloc 72
    if m <> 0 then uacFillReq m op dci a16 a24 buf off a64
    m

// stream / interrupt completions that arrive while a control call waits
let uacPend : int[] = Array.zeroCreate 64
let mutable uacPendCount = 0

let uacDefer (r: int) =
    if uacPendCount < 64 then
        uacPend.[uacPendCount] <- r
        uacPendCount <- uacPendCount + 1
    else msgRelease r

// Post a request and wait for it; returns its status (msg released)
let uacCall (m: int) =
    if m = 0 then -12
    elif uacPost m = 0 then
        msgRelease m
        -11
    else
        let mutable st = -110
        let mutable waiting = 1
        while waiting = 1 do
            let r = syncUs (Recv uacReply) 3000000
            if r <= 0 then waiting <- 0
            elif r = m then
                st <- msgReadI64 m 48
                msgRelease m
                waiting <- 0
            else uacDefer r
        if st = -19 then uacGone <- 1
        st

let uacCtrl (bm: int) (rq: int) (wv: int) (wi: int) (wl: int) =
    let setup = int64 (bm &&& 0xFF) ||| (int64 (rq &&& 0xFF) <<< 8) ||| (int64 (wv &&& 0xFFFF) <<< 16) ||| (int64 (wi &&& 0xFFFF) <<< 32)
    uacCall (uacNewReq UAC_OP_CTRL 0 setup wl uacIo 0 0)

// UAC2 class requests (5.2.2): CUR = 1, RANGE = 2; entity requests to the AC interface
let uacGetCur (ent: int) (cs: int) (cn: int) (len: int) =
    uacCtrl 0xA1 1 ((cs <<< 8) ||| cn) ((ent <<< 8) ||| uacAcIf) len

let uacSetCur (ent: int) (cs: int) (cn: int) (len: int) =
    uacCtrl 0x21 1 ((cs <<< 8) ||| cn) ((ent <<< 8) ||| uacAcIf) len

let uacSetIf (ifn: int) (alt: int) =
    uacCall (uacNewReq UAC_OP_SETIF 0 (int64 (ifn ||| (alt <<< 8))) 0 0 0 0)

// ---------------------------------------------------------------------------
// Descriptor parsing (UAC2 4.7 / 4.9)
// ---------------------------------------------------------------------------
let uacTermOf (id: int) =
    let mutable r = -1
    let mutable i = 0
    while i < uacTermN do
        if uacTermId.[i] = id then r <- i
        i <- i + 1
    r

let uacParseIt (a: KPtr) (dl: int) =
    if dl >= 17 && uacTermN < 16 then
        let t = uacTermN
        uacTermId.[t] <- kRd8 a 3
        uacTermType.[t] <- uacLe16 a 4
        uacTermIn.[t] <- 1
        uacTermClk.[t] <- kRd8 a 7
        uacTermSrc.[t] <- 0
        uacTermConn.[t] <- if (uacLe16 a 14 &&& 0x0C) <> 0 then 1 else 0
        uacTermPlug.[t] <- 1
        uacTermN <- t + 1

let uacParseOt (a: KPtr) (dl: int) =
    if dl >= 12 && uacTermN < 16 then
        let t = uacTermN
        uacTermId.[t] <- kRd8 a 3
        uacTermType.[t] <- uacLe16 a 4
        uacTermIn.[t] <- 0
        uacTermSrc.[t] <- kRd8 a 7
        uacTermClk.[t] <- kRd8 a 8
        uacTermConn.[t] <- if (uacLe16 a 9 &&& 0x0C) <> 0 then 1 else 0
        uacTermPlug.[t] <- 1
        uacTermN <- t + 1

let uacFuCtls (f: int) (a: KPtr) (nc: int) =
    let mutable c = 0
    while c < nc do
        uacFuCtl.[f * 9 + c] <- uacLe32 a (5 + c * 4)
        c <- c + 1

let uacParseFu (a: KPtr) (dl: int) =
    if dl >= 10 && uacFuN < 16 then
        let f = uacFuN
        uacFuId.[f] <- kRd8 a 3
        uacFuSrc.[f] <- kRd8 a 4
        let n = (dl - 6) / 4
        let nc = if n > 9 then 9 else n
        uacFuCh.[f] <- nc - 1
        uacFuCtls f a nc
        uacFuN <- f + 1

let uacParseAc (a: KPtr) (dl: int) =
    let st = kRd8 a 2
    if st = 0x0A && dl >= 8 && uacClkN < 16 then
        uacClkId.[uacClkN] <- kRd8 a 3
        uacClkN <- uacClkN + 1
    elif st = 0x02 then uacParseIt a dl
    elif st = 0x03 then uacParseOt a dl
    elif st = 0x06 then uacParseFu a dl

let uacParseAs (a: KPtr) (dl: int) =
    let st = kRd8 a 2
    if st = 0x01 && dl >= 16 then
        uacPLink <- kRd8 a 3
        uacPCh <- kRd8 a 10
    elif st = 0x02 && dl >= 6 then
        uacPSlot <- kRd8 a 4
        uacPBits <- kRd8 a 5

let uacParseIf (a: KPtr) =
    uacPIf <- kRd8 a 2
    uacPAlt <- kRd8 a 3
    uacPCls <- kRd8 a 5
    uacPSub <- kRd8 a 6
    uacPLink <- 0
    uacPCh <- 0
    uacPSlot <- 0
    uacPBits <- 0
    if uacPCls = 1 && uacPSub = 1 && uacAcIf < 0 then uacAcIf <- uacPIf

// An iso endpoint of an AS alt: the first 16-bit alt per direction wins
// (a later 24-bit alt of the same interface is not taken)
let uacPickStream (s: int) (addr: int) (mp: int) =
    if uacSOk.[s] = 0 && uacPSlot = 2 && uacPBits = 16 && uacPCh >= 1 && uacPCh <= 2 then
        uacSIf.[s] <- uacPIf
        uacSAlt.[s] <- uacPAlt
        uacSEp.[s] <- addr
        uacSMaxp.[s] <- mp &&& 0x7FF
        uacSCh.[s] <- uacPCh
        uacSTerm.[s] <- uacPLink
        uacSOk.[s] <- 1

let uacParseEp (a: KPtr) =
    let addr = kRd8 a 2
    let attr = kRd8 a 3 &&& 3
    let mp = uacLe16 a 4
    if uacPCls = 1 && uacPSub = 1 && attr = 3 && (addr &&& 0x80) <> 0 then
        uacIntDci <- (addr &&& 15) * 2 + 1
    elif uacPCls = 1 && uacPSub = 2 && attr = 1 && uacPAlt > 0 then
        if (addr &&& 0x80) = 0 then uacPickStream 0 addr mp
        else uacPickStream 1 addr mp

let uacParseReset () =
    uacClkN <- 0
    uacTermN <- 0
    uacFuN <- 0
    uacAcIf <- -1
    uacIntDci <- 0
    uacPCls <- 0
    uacSOk.[0] <- 0
    uacSOk.[1] <- 0

let uacParse () =
    let b = bufAddrK (bufH uacCfg)
    uacParseReset ()
    let mutable pos = 0
    while pos + 2 <= uacCfgLen do
        let a = kAdd b pos
        let dl = kRd8 a 0
        let dt = kRd8 a 1
        if dl < 2 then pos <- uacCfgLen
        else
            if dt = 4 && dl >= 9 then uacParseIf a
            elif dt = 5 && dl >= 7 then uacParseEp a
            elif dt = 0x24 && uacPCls = 1 && uacPSub = 1 then uacParseAc a dl
            elif dt = 0x24 && uacPCls = 1 && uacPSub = 2 then uacParseAs a dl
            pos <- pos + dl

// clock of a stream: its terminal's bCSourceID
let uacLinkClocks () =
    let mutable s = 0
    while s < 2 do
        let t = uacTermOf uacSTerm.[s]
        uacSClk.[s] <- if t >= 0 then uacTermClk.[t] else 0
        s <- s + 1

// ---------------------------------------------------------------------------
// Controls
// ---------------------------------------------------------------------------
// clock SAM_FREQ (CS 1) = 48000, read back; 0 on success
let uacSetClock (clk: int) =
    if clk = 0 then -1
    else
        let a = bufAddrK (bufH uacIo)
        kWr32 a 0 48000
        let st = uacSetCur clk 1 0 4
        if st <> 0 then st
        else
            kWr32 a 0 0
            let st2 = uacGetCur clk 1 0 4
            if st2 <> 0 then st2
            elif kRd32 a 0 = 48000 then 0
            else -5

// Unmute (CS 1) and 0 dB (CS 2) wherever the feature unit has the control
let uacFuDefaults (f: int) =
    let a = bufAddrK (bufH uacIo)
    let mutable c = 0
    while c <= uacFuCh.[f] do
        let ctl = uacFuCtl.[f * 9 + c]
        if (ctl &&& 3) = 3 then
            kWr8 a 0 0
            let _ = uacSetCur uacFuId.[f] 1 c 1
            ()
        if (ctl &&& 0x0C) = 0x0C then
            kWr16 a 0 0
            let _ = uacSetCur uacFuId.[f] 2 c 2
            ()
        c <- c + 1

// Connector (CS 2, UAC2 5.2.5.1.4 / 5.2.5.2.4): 6 bytes, bNrChannels = 0
// when nothing is plugged into the jack
let uacReadConn (t: int) =
    let a = bufAddrK (bufH uacIo)
    kWr8 a 0 0
    let st = uacGetCur uacTermId.[t] 2 0 6
    if st = 0 then
        uacTermPlug.[t] <- if kRd8 a 0 > 0 then 1 else 0
    st

// The jacks: the output terminal of the playback chain, the input terminal
// of the capture chain (non-streaming terminals with a connector control)
let uacJackState () =
    let mutable hp = 1
    let mutable mic = 1
    let mutable t = 0
    while t < uacTermN do
        if uacTermConn.[t] = 1 && uacTermType.[t] <> 0x0101 then
            if uacTermIn.[t] = 0 then hp <- uacTermPlug.[t]
            else mic <- uacTermPlug.[t]
        t <- t + 1
    uacHp <- hp
    uacMic <- mic

let uacReadJacks () =
    let mutable t = 0
    while t < uacTermN do
        if uacTermConn.[t] = 1 then
            let _ = uacReadConn t
            ()
        t <- t + 1
    uacJackState ()

// ---------------------------------------------------------------------------
// Streams: UAC_K requests of UAC_TDS TDs (1 ms each at full speed)
// ---------------------------------------------------------------------------
let UAC_K = 4
let UAC_TDS = 8
let UAC_STRIDE = 512
let uacDBuf : int[] = Array.zeroCreate 8          // s * 4 + k
let uacRBuf : int[] = Array.zeroCreate 8
let uacMsg : int[] = Array.zeroCreate 8
let uacBusy : int[] = Array.zeroCreate 8
let uacRun : int[] = Array.zeroCreate 2           // 1 running, 2 draining
let uacCur : int[] = Array.zeroCreate 2           // client buf being played / filled
let uacCurOff : int[] = Array.zeroCreate 2
let uacOut : int[] = Array.zeroCreate 2           // requests with the driver
let mutable uacPhase = 0                          // 48 kHz frames per ms: always 48

let uacStreamBufs () =
    let mutable i = 0
    while i < 8 do
        if uacDBuf.[i] = 0 then uacDBuf.[i] <- bufAlloc (UAC_TDS * UAC_STRIDE)
        if uacRBuf.[i] = 0 then uacRBuf.[i] <- bufAlloc 4096
        if uacMsg.[i] = 0 then uacMsg.[i] <- msgAlloc 72
        i <- i + 1

let uacIndexOf (m: int) =
    let mutable r = -1
    let mutable i = 0
    while i < 8 do
        if uacMsg.[i] = m then r <- i
        i <- i + 1
    r

// next client buf of stream s (0 when none)
let uacNextBuf (s: int) =
    if uacCur.[s] = 0 then
        let h = ringTryRead (uacFillRing s)
        if h > 0 then
            uacCur.[s] <- h
            uacCurOff.[s] <- 0
    uacCur.[s]

let uacGiveBack (s: int) =
    let h = uacCur.[s]
    if h <> 0 then
        uacCur.[s] <- 0
        uacCurOff.[s] <- 0
        if ringTryWriteWake (uacDoneRing s) h = 0 then bufRelease h

// Copy up to `frames` stereo frames of client data to a; returns frames copied
let uacTakeFrames (a: KPtr) (frames: int) =
    let mutable got = 0
    let mutable more = 1
    while got < frames && more = 1 do
        let h = uacNextBuf 0
        if h = 0 then more <- 0
        else
            let off = uacCurOff.[0]
            let avail = (UAC_PERIOD - off) / 4
            let n = if avail < frames - got then avail else frames - got
            kCopy (kAdd a (got * 4)) (kAdd (bufAddrK (bufH h)) off) (n * 4)
            got <- got + n
            uacCurOff.[0] <- off + n * 4
            if uacCurOff.[0] >= UAC_PERIOD then uacGiveBack 0
    got

// Fill playback request k: 48 frames per TD; returns frames of client data
// (0: nothing to send). Missing data is silence (an underrun), the last TD of
// a drained stream is padded to a whole frame's worth.
let uacFillOut (k: int) =
    let d = bufAddrK (bufH uacDBuf.[k])
    let r = bufAddrK (bufH uacRBuf.[k])
    let mutable total = 0
    let mutable i = 0
    while i < UAC_TDS do
        let a = kAdd d (i * UAC_STRIDE)
        let got = uacTakeFrames a 48
        if got < 48 then kZero (kAdd a (got * 4)) ((48 - got) * 4)
        if got = 0 && uacRun.[0] = 1 then uacUnder.[0] <- uacUnder.[0] + 1
        total <- total + got
        kWr64 r (i * 8) 192L
        i <- i + 1
    total

let uacSubmitOut (k: int) =
    let dci = (uacSEp.[0] &&& 15) * 2
    let got = uacFillOut k
    if got = 0 && uacRun.[0] = 2 then 0
    else
        uacFillReq uacMsg.[k] UAC_OP_ISO_OUT dci (int64 UAC_TDS) UAC_STRIDE uacDBuf.[k] 0 uacRBuf.[k]
        if uacPost uacMsg.[k] = 1 then
            uacBusy.[k] <- 1
            uacOut.[0] <- uacOut.[0] + 1
            1
        else 0

let uacSubmitIn (k: int) =
    let dci = (uacSEp.[1] &&& 15) * 2 + 1
    uacFillReq uacMsg.[k] UAC_OP_ISO_IN dci (int64 UAC_TDS) UAC_STRIDE uacDBuf.[k] 0 uacRBuf.[k]
    if uacPost uacMsg.[k] = 1 then
        uacBusy.[k] <- 1
        uacOut.[1] <- uacOut.[1] + 1
        1
    else 0

// Captured TD: n bytes of the device's channels -> stereo client bufs
let uacCaptureTd (a: KPtr) (n: int) =
    let ch = uacSCh.[1]
    let frames = n / (2 * ch)
    let mutable i = 0
    while i < frames do
        let h = uacNextBuf 1
        if h = 0 then
            uacOver.[1] <- uacOver.[1] + (frames - i)
            i <- frames
        else
            let l = kRd16 a (i * 2 * ch)
            let r = if ch > 1 then kRd16 a (i * 2 * ch + 2) else l
            let o = kAdd (bufAddrK (bufH h)) uacCurOff.[1]
            kWr16 o 0 l
            kWr16 o 2 r
            uacCurOff.[1] <- uacCurOff.[1] + 4
            uacFrames.[1] <- uacFrames.[1] + 1
            if uacCurOff.[1] >= UAC_PERIOD then uacGiveBack 1
            i <- i + 1

let uacConsumeIn (k: int) =
    let d = bufAddrK (bufH uacDBuf.[k])
    let r = bufAddrK (bufH uacRBuf.[k])
    let mutable i = 0
    while i < UAC_TDS do
        let v = kRd64 r (i * 8)                   // actual | cc << 32
        let cc = int ((v >>> 32) &&& 0xFFL)
        let n = int (v &&& 0xFFFFFL)
        if (cc = 1 || cc = 13) && n > 0 then uacCaptureTd (kAdd d (i * UAC_STRIDE)) n
        i <- i + 1

let uacCountOut (k: int) =
    let r = bufAddrK (bufH uacRBuf.[k])
    let mutable i = 0
    while i < UAC_TDS do
        let v = kRd64 r (i * 8)
        uacFrames.[0] <- uacFrames.[0] + int (v &&& 0xFFFFFL) / 4
        i <- i + 1

// ---------------------------------------------------------------------------
// Commands from the client
// ---------------------------------------------------------------------------
let uacAckCmd (c: int) = ringTryWriteWake uacAck c |> ignore

let uacFlushFill (s: int) =
    uacGiveBack s
    let mutable h = ringTryRead (uacFillRing s)
    while h > 0 do
        if ringTryWriteWake (uacDoneRing s) h = 0 then bufRelease h
        h <- ringTryRead (uacFillRing s)

let uacSubmitAll (s: int) =
    let mutable k = 0
    while k < UAC_K do
        let i = s * 4 + k
        if s = 0 then uacSubmitOut i |> ignore
        else uacSubmitIn i |> ignore
        k <- k + 1

let uacStartStream (s: int) =
    if uacGone = 1 || uacSOk.[s] = 0 then -19
    elif uacRun.[s] <> 0 then 0
    else
        uacStreamBufs ()
        let st = uacSetIf uacSIf.[s] uacSAlt.[s]
        if st <> 0 then st
        else
            uacRun.[s] <- 1
            uacSubmitAll s
            0

// Stream fully stopped (no request out): alt 0, client bufs back
let uacStreamOff (s: int) =
    uacRun.[s] <- 0
    let _ = uacSetIf uacSIf.[s] 0
    uacFlushFill s

let uacStopStream (s: int) =
    if uacRun.[s] <> 0 then
        uacRun.[s] <- 3
        let dci = if s = 0 then (uacSEp.[0] &&& 15) * 2 else (uacSEp.[1] &&& 15) * 2 + 1
        let _ = uacCall (uacNewReq UAC_OP_STOP dci 0L 0 0 0 0)
        ()

let uacStatus (s: int) =
    let h = bufAlloc (UAS_FIELDS * 8)
    if h <> 0 then
        let a = bufAddrK (bufH h)
        kZero a (UAS_FIELDS * 8)
        let outOk = if uacGone = 0 then uacSOk.[0] else 0
        let inOk = if uacGone = 0 then uacSOk.[1] else 0
        kWr64 a (UAS_OUT * 8) (int64 outOk)
        kWr64 a (UAS_IN * 8) (int64 inOk)
        kWr64 a (UAS_HP * 8) (int64 (uacHp))
        kWr64 a (UAS_JACK_EVENTS * 8) (int64 (uacJackEvents))
        kWr64 a (UAS_FRAMES * 8) (int64 (uacFrames.[s &&& 1]))
        kWr64 a (UAS_UNDERRUNS * 8) (int64 (uacUnder.[s &&& 1]))
        kWr64 a (UAS_OVERRUNS * 8) (int64 (uacOver.[s &&& 1]))
        kWr64 a (UAS_MIC * 8) (int64 (uacMic))
        kWr64 a (UAS_RATE * 8) (int64 (uacRate))
        kWr64 a (UAS_ERRORS * 8) (int64 (uacErrors))
        if ringTryWriteWake uacStat h = 0 then bufRelease h

let uacCommand (c: int) =
    let s = c &&& 1
    let op = c &&& 0xF00
    if op = UAC_CMD_START then
        let st = uacStartStream s
        if st <> 0 then
            putS "[UAC] start failed st="
            putd st
            nl ()
        uacAckCmd c
    elif op = UAC_CMD_DRAIN then
        if uacRun.[s] = 1 then uacRun.[s] <- 2
        else uacAckCmd c
    elif op = UAC_CMD_STOP then
        // acked once the last request is back (uacStreamDone)
        if uacRun.[s] <> 0 then uacStopStream s
        else uacAckCmd c
    elif op = UAC_CMD_STATUS then uacStatus s

// ---------------------------------------------------------------------------
// Completions
// ---------------------------------------------------------------------------
let uacJackMsg () =
    // interrupt data message (UAC2 6.1): bInfo, bAttribute, wValue, wIndex
    let a = bufAddrK (bufH uacIntBuf)
    let attr = kRd8 a 1
    let cs = kRd8 a 3
    let ent = kRd8 a 5
    let t = uacTermOf ent
    if attr = 1 && cs = 2 && t >= 0 && uacTermConn.[t] = 1 then
        let oldHp = uacHp
        let oldMic = uacMic
        let _ = uacReadConn t
        uacJackState ()
        uacJackEvents <- uacJackEvents + 1
        putS "[UAC] jack terminal "
        putd ent
        putS " headphone="
        putd uacHp
        putS " mic="
        putd uacMic
        nl ()
        if uacHp <> oldHp || uacMic <> oldMic then
            ringTryWriteWake uacEvents (UAC_EV_JACK ||| uacHp ||| (uacMic <<< 1)) |> ignore

let uacArmInt () =
    if uacIntDci <> 0 && uacGone = 0 then
        if uacIntMsg = 0 then uacIntMsg <- msgAlloc 72
        if uacIntBuf = 0 then uacIntBuf <- bufAlloc 64
        uacFillReq uacIntMsg UAC_OP_INTR uacIntDci 6L 0 uacIntBuf 0 0
        let _ = uacPost uacIntMsg
        ()

let uacIntDone () =
    let st = msgReadI64 uacIntMsg 48
    if st = 0 then
        uacJackMsg ()
        uacArmInt ()
    elif st = -19 then uacGone <- 1
    else
        uacErrors <- uacErrors + 1

let uacStreamDone (i: int) =
    let s = i / 4
    uacBusy.[i] <- 0
    uacOut.[s] <- uacOut.[s] - 1
    let st = msgReadI64 uacMsg.[i] 48
    if st <> 0 && st <> -125 then uacErrors <- uacErrors + 1
    if st = -19 then uacGone <- 1
    if s = 0 then uacCountOut i else uacConsumeIn i
    let again = uacRun.[s] = 1 || (s = 0 && uacRun.[s] = 2)
    if again && uacGone = 0 && st = 0 then
        if s = 0 then uacSubmitOut i |> ignore
        else uacSubmitIn i |> ignore
    if uacOut.[s] = 0 && uacRun.[s] <> 0 then
        let how = uacRun.[s]
        uacStreamOff s
        if how = 2 then uacAckCmd (UAC_CMD_DRAIN ||| s)
        if how = 3 then uacAckCmd (UAC_CMD_STOP ||| s)

let uacReplyMsg (r: int) =
    if r = uacIntMsg then uacIntDone ()
    else
        let i = uacIndexOf r
        if i >= 0 then uacStreamDone i
        else msgRelease r

let uacDrainPend () =
    while uacPendCount > 0 do
        uacPendCount <- uacPendCount - 1
        uacReplyMsg uacPend.[uacPendCount]

// ---------------------------------------------------------------------------
// Attach
// ---------------------------------------------------------------------------
let uacPrintStream (s: int) =
    putS (if s = 0 then "[UAC] playback if=" else "[UAC] capture if=")
    putd uacSIf.[s]
    putS " alt="
    putd uacSAlt.[s]
    putS " ep="
    putx32 uacSEp.[s]
    putS " maxp="
    putd uacSMaxp.[s]
    putS " ch="
    putd uacSCh.[s]
    putS " terminal="
    putd uacSTerm.[s]
    putS " clock="
    putd uacSClk.[s]
    nl ()

let uacSetupStream (s: int) =
    if uacSOk.[s] = 1 then
        uacPrintStream s
        let st = uacSetClock uacSClk.[s]
        if st <> 0 then
            putS "[UAC] clock "
            putd uacSClk.[s]
            putS " 48000 Hz failed st="
            putd st
            nl ()
            uacSOk.[s] <- 0
        else uacRate <- 48000

let uacAttach (m: int) =
    uacSlot <- (msgReadI64 m 8 >>> 8) &&& 0x7F
    uacCfg <- msgReadI64 m 32
    uacCfgLen <- msgReadI64 m 24
    uacReq <- msgReadI64 m 40
    uacGone <- 0
    if uacIo = 0 then uacIo <- bufAlloc 4096
    uacParse ()
    uacLinkClocks ()
    putS "[UAC] device slot="
    putd uacSlot
    putS " speed="
    putd (msgReadI64 m 16)
    putS " ac-if="
    putd uacAcIf
    putS " clocks="
    putd uacClkN
    putS " terminals="
    putd uacTermN
    putS " fus="
    putd uacFuN
    putS " int-dci="
    putd uacIntDci
    nl ()
    uacSetupStream 0
    uacSetupStream 1
    let mutable f = 0
    while f < uacFuN do
        uacFuDefaults f
        f <- f + 1
    uacReadJacks ()
    putS "[UAC] ready out="
    putd uacSOk.[0]
    putS " in="
    putd uacSOk.[1]
    putS " headphone="
    putd uacHp
    putS " mic="
    putd uacMic
    nl ()
    uacArmInt ()
    bufRelease uacCfg
    uacCfg <- 0

let uacDetach () =
    uacGone <- 1
    putS "[UAC] device gone slot="
    putd uacSlot
    nl ()

let uacClassMsg (m: int) =
    let kind = msgReadI64 m 0
    if kind = 1 then uacAttach m
    elif kind = 2 then uacDetach ()
    msgRelease m

// Values on the three rings: client commands are small (< 0x1000); msgs are
// told apart by their first field (class: 1/2, requests: op 10..16)
let uacDispatch (r: int) =
    if r < 0x1000 then uacCommand r
    else
        let k = msgReadI64 r 0
        if k = 1 || k = 2 then uacClassMsg r
        else uacReplyMsg r

let rec uacLoop () =
    let r = sync (Choose(Recv uacReply, Choose(Recv uacCtl, Recv uacClassRing))) 0
    if r > 0 then uacDispatch r
    uacDrainPend ()
    uacLoop ()

let uacProc () = uacLoop ()

// ---------------------------------------------------------------------------
// Self-test client (behind the audio interface only)
// ---------------------------------------------------------------------------
let UAT_PLAY_PERIODS = 94          // 96256 frames, ~2 s
let UAT_REC_PERIODS = 47           // 48128 frames, ~1 s
let mutable uatSeq = 0
let mutable uatChk = 0
let mutable uatOk = 0
let mutable uatBad = 0
let mutable uatPhase = -1
let mutable uatSkip = 0

let uatPat (n: int) = (n * 3 + 0x1234) &&& 0xFFFF

let uatWaitCmd (c: int) (ms: int) =
    let mutable got = 0
    let t0 = int64 (cpuRdtsc ())
    let limit = int64 ms * 1000L * int64 tscPerUs
    while got = 0 && int64 (cpuRdtsc ()) - t0 < limit do
        let v = syncUs (Recv uacAck) 100000
        if v = c then got <- 1
    got

let uatStatus (s: int) (field: int) =
    let _ = ringTryWriteWake uacCtl (UAC_CMD_STATUS ||| s)
    let h = syncUs (Recv uacStat) 2000000
    if h > 0 then
        let v = int (kRd64 (bufAddrK (bufH h)) (field * 8))
        bufRelease h
        v
    else -1

let uatFillPlay (h: int) =
    let a = bufAddrK (bufH h)
    let mutable i = 0
    while i < 1024 do
        let l = uatPat (uatSeq + i)
        kWr16 a (i * 4) l
        kWr16 a (i * 4 + 2) (l ^^^ 0x5A5A)
        i <- i + 1
    uatSeq <- uatSeq + 1024

// Play UAT_PLAY_PERIODS periods, 4 bufs in flight, then drain
let uatPlay () =
    uatSeq <- 0
    let mutable sent = 0
    let mutable k = 0
    while k < 4 do
        let h = bufAlloc UAC_PERIOD
        uatFillPlay h
        if ringTryWriteWake uacFill0 h = 1 then sent <- sent + 1
        else bufRelease h
        k <- k + 1
    let _ = ringTryWriteWake uacCtl (UAC_CMD_START ||| 0)
    let started = uatWaitCmd (UAC_CMD_START ||| 0) 3000
    let mutable idle = 0
    while started = 1 && sent < UAT_PLAY_PERIODS && idle < 30 do
        let h = syncUs (Recv uacDone0) 100000
        if h > 0 then
            idle <- 0
            uatFillPlay h
            if ringTryWriteWake uacFill0 h = 1 then sent <- sent + 1
            else bufRelease h
        else idle <- idle + 1
    let _ = ringTryWriteWake uacCtl (UAC_CMD_DRAIN ||| 0)
    let drained = uatWaitCmd (UAC_CMD_DRAIN ||| 0) 5000
    // the bufs come back on the done ring
    let mutable h2 = ringTryRead uacDone0
    while h2 > 0 do
        bufRelease h2
        h2 <- ringTryRead uacDone0
    let frames = uatStatus 0 UAS_FRAMES
    putS "[UAC] play periods="
    putd sent
    putS " frames="
    putd frames
    putS " drained="
    putd drained
    putS " underruns="
    putd (uatStatus 0 UAS_UNDERRUNS)
    nl ()
    if started = 1 && drained = 1 && sent = UAT_PLAY_PERIODS then 1 else 0

// Check one captured period (L channel: pattern from the first non-zero frame)
let uatCheck (h: int) =
    let a = bufAddrK (bufH h)
    let mutable i = 0
    while i < 1024 do
        let l = kRd16 a (i * 4)
        let r = kRd16 a (i * 4 + 2)
        if uatPhase < 0 && l = 0 then uatSkip <- uatSkip + 1
        else
            if uatPhase < 0 then uatPhase <- (((l - 0x1234) &&& 0xFFFF) * 0xAAAB) &&& 0xFFFF
            if l = uatPat uatPhase && r = l then uatOk <- uatOk + 1
            else uatBad <- uatBad + 1
            uatPhase <- uatPhase + 1
        i <- i + 1
    uatChk <- uatChk + 1024

let uatRecord () =
    uatChk <- 0
    uatOk <- 0
    uatBad <- 0
    uatPhase <- -1
    uatSkip <- 0
    let mutable k = 0
    while k < 8 do
        let h = bufAlloc UAC_PERIOD
        if ringTryWriteWake uacFill1 h = 0 then bufRelease h
        k <- k + 1
    let _ = ringTryWriteWake uacCtl (UAC_CMD_START ||| 1)
    let started = uatWaitCmd (UAC_CMD_START ||| 1) 3000
    let mutable got = 0
    let mutable idle = 0
    while started = 1 && got < UAT_REC_PERIODS && idle < 30 do
        let h = syncUs (Recv uacDone1) 100000
        if h > 0 then
            idle <- 0
            uatCheck h
            got <- got + 1
            if ringTryWriteWake uacFill1 h = 0 then bufRelease h
        else idle <- idle + 1
    let _ = ringTryWriteWake uacCtl (UAC_CMD_STOP ||| 1)
    let _ = uatWaitCmd (UAC_CMD_STOP ||| 1) 3000
    let mutable h2 = ringTryRead uacDone1
    while h2 > 0 do
        bufRelease h2
        h2 <- ringTryRead uacDone1
    putS "[UAC] record periods="
    putd got
    putS " frames="
    putd uatChk
    putS " ok="
    putd uatOk
    putS " bad="
    putd uatBad
    putS " skipped="
    putd uatSkip
    putS " overruns="
    putd (uatStatus 1 UAS_OVERRUNS)
    nl ()
    if got = UAT_REC_PERIODS && uatBad = 0 && uatOk > 40000 then 1 else 0

let uacTestProc () =
    // wait for a device (up to 20 s)
    let mutable ready = 0
    let mutable tries = 0
    while ready = 0 && tries < 100 do
        if uatStatus 0 UAS_OUT = 1 then ready <- 1
        else
            let _ = syncUs Never 200000
            tries <- tries + 1
    if ready = 0 then putS "[UAC] TEST FAIL no device\n"
    else
        putS "[UAC] test: out="
        putd (uatStatus 0 UAS_OUT)
        putS " in="
        putd (uatStatus 0 UAS_IN)
        putS " headphone="
        putd (uatStatus 0 UAS_HP)
        putS " mic="
        putd (uatStatus 0 UAS_MIC)
        putS " rate="
        putd (uatStatus 0 UAS_RATE)
        nl ()
        let play = uatPlay ()
        let rec1 = if uatStatus 0 UAS_IN = 1 then uatRecord () else 0
        let errs = uatStatus 0 UAS_ERRORS
        if play = 1 && rec1 = 1 && errs = 0 then putS "[UAC] TEST PASS"
        else putS "[UAC] TEST FAIL"
        putS " play="
        putd play
        putS " record="
        putd rec1
        putS " errors="
        putd errs
        nl ()

// ---------------------------------------------------------------------------
// Boot
// ---------------------------------------------------------------------------
// Before xHCI enumeration: claim the audio class
let uacRegister () =
    uacClassRing <- ringCreate 16
    uacReply <- ringCreate 64
    uacCtl <- ringCreate 16
    uacAck <- ringCreate 16
    uacStat <- ringCreate 16
    uacEvents <- ringCreate 16
    uacFill0 <- ringCreate 64
    uacFill1 <- ringCreate 64
    uacDone0 <- ringCreate 64
    uacDone1 <- ringCreate 64
    usbClassRegister 0x01 uacClassRing
    if fwcfgFind "opt/fsc/uactest" <> 0 then uacSelfTest <- 0

// After usbStackStart: the driver (and the self-test client)
let uacStart () =
    if xhciFound = 1 then
        uacPid <- spawnWith 65536 0 0 (fun () -> uacProc ())
        putS "[UAC] driver pid="
        putd uacPid
        if uacSelfTest = 1 then
            uacTestPid <- spawnWith 16384 0 0 (fun () -> uacTestProc ())
            putS " test pid="
            putd uacTestPid
        nl ()
