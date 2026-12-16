s=open('mt7922.fs').read()
def R(a,b,many=False):
    global s
    n=s.count(a)
    assert n>=1, ("MISSING",a[:100])
    if not many: assert n==1, (n,a[:100])
    s=s.replace(a,b)
R("// ============================================================================\n\nlet mtVector = 0x79\nlet mtM32 = (1 <<< 32) - 1\n",
  "// int32-clean (os/addr.fs): BAR = MmioBase, DMA areas = KPtr (identity-mapped, programmed as\n// DmaAddr), ring items / buf handles stay int until M6.\n// ============================================================================\n\nlet mtVector = 0x79\n")
R("let mutable mtBar = 0\nlet mutable mtFlag = 0\n","let mutable mtBar : MmioBase = mmioOf 0L\nlet mutable mtFlag : KPtr = kptrNull    // WaitFlag word (+0), ISR stub at +2048\n")
for v in ["mtTx0","mtTx0Buf","mtTxTok","mtFwdl","mtMcu","mtMcuBuf","mtRx0","mtRx0Buf","mtRx4","mtRx4Buf","mtRx2","mtRx2Buf","mtEvt","mtScratch","mtSeenTab"]:
    import re
    pat=re.compile(r"^let mutable %s = 0( *)(.*)$"%v, re.M)
    assert len(pat.findall(s))==1, v
    s=pat.sub(lambda m: "let mutable %s : KPtr = kptrNull%s"%(v,("  "+m.group(2)) if m.group(2) else ""), s)
R("""let mtR (off: int) = ptrRead32 (mtBar + off) &&& mtM32
let mtW (off: int) (v: int) = ptrWrite32 (mtBar + off) (v &&& mtM32)""","""let mtR (off: int) = mmioRd32 mtBar off
let mtW (off: int) (v: int) = mmioWr32 mtBar off v""")
R("let rd32be (a: int) = (rd8 a <<< 24) ||| (rd8 (a + 1) <<< 16) ||| (rd8 (a + 2) <<< 8) ||| rd8 (a + 3)\n","")
R("""let mtBarBase () =
    let lo = pciRead32 mtBus mtDev mtFn 0x10 &&& mtM32
    if (lo &&& 6) = 4 then
        let hi = pciRead32 mtBus mtDev mtFn 0x14 &&& mtM32
        (hi <<< 32) ||| (lo &&& ~~~0xF)
    else lo &&& ~~~0xF""","""let mtBarBase () : int64 = wfBar64 (pciRead32 mtBus mtDev mtFn 0x10) (pciRead32 mtBus mtDev mtFn 0x14)""")
R("""    let page = pageAllocContiguous 1
    mtFlag <- page
    if page <> 0 then
        memzero page 4096
        iwlWriteStub (page + 2048) page
        idtSetEntry mtVector (page + 2048)""","""    let page = wfDmaK 4096
    mtFlag <- page
    if page <> kptrNull then
        iwlWriteStub (wfKInt (kAdd page 2048)) (wfKInt page)
        idtSetEntry mtVector (wfKInt (kAdd page 2048))""")
R("""let mtDescSet (d: int) (buf: int) (ctrl: int) =
    ptrWrite32 d (buf &&& mtM32)
    ptrWrite32 (d + 4) (ctrl &&& mtM32)
    ptrWrite32 (d + 8) 0
    ptrWrite32 (d + 12) ((buf >>> 32) &&& 0xF)

let mtRingProg (reg: int) (rb: int) (n: int) (cidx: int) =
    mtW reg (rb &&& mtM32)""","""let mtDescSet (d: KPtr) (buf: DmaAddr) (ctrl: int) =
    kWr32 d 0 (int (dmaRaw buf))
    kWr32 d 4 ctrl
    kWr32 d 8 0
    kWr32 d 12 (int ((dmaRaw buf >>> 32) &&& 0xFL))

let mtRingProg (reg: int) (rb: KPtr) (n: int) (cidx: int) =
    mtW reg (int (dmaRaw (dmaOfKva rb)))""")
R("""let mtRxRingInit (ring: int) (n: int) =
    let d = iwlDma (n * 16)
    let b = iwlDma (n * mtRxBuf)
    let mutable i = 0
    while i < n do
        mtDescSet (d + i * 16) (b + i * mtRxBuf) (mtRxBuf <<< 16)""","""let mtRxRingInit (ring: int) (n: int) (b: KPtr) : KPtr =
    let d = wfDmaK (n * 16)
    let mutable i = 0
    while i < n do
        mtDescSet (kAdd d (i * 16)) (dmaOfKva (kAdd b (i * mtRxBuf))) (mtRxBuf <<< 16)""")
s=s.replace("<- iwlDma ","<- wfDmaK ")
R("""    mtRx0 <- mtRxRingInit 0 mtRx0N
    mtRx0Buf <- ptrRead32 mtRx0 &&& mtM32
    mtRx4 <- mtRxRingInit 4 mtRx4N
    mtRx4Buf <- ptrRead32 mtRx4 &&& mtM32
    mtRx2 <- mtRxRingInit 2 mtRx2N
    mtRx2Buf <- ptrRead32 mtRx2 &&& mtM32
    mtW mtRstDtx mtM32""","""    mtRx0Buf <- wfDmaK (mtRx0N * mtRxBuf)
    mtRx0 <- mtRxRingInit 0 mtRx0N mtRx0Buf
    mtRx4Buf <- wfDmaK (mtRx4N * mtRxBuf)
    mtRx4 <- mtRxRingInit 4 mtRx4N mtRx4Buf
    mtRx2Buf <- wfDmaK (mtRx2N * mtRxBuf)
    mtRx2 <- mtRxRingInit 2 mtRx2N mtRx2Buf
    mtW mtRstDtx -1""")
R("    mtW mtIntSta mtM32\n","    mtW mtIntSta -1\n")
R("""let mtTxPut (ring: int) (rb: int) (n: int) (idx: int) (buf: int) (len: int) =
    mtDescSet (rb + idx * 16) buf""","""let mtTxPut (ring: int) (rb: KPtr) (n: int) (idx: int) (buf: DmaAddr) (len: int) =
    mtDescSet (kAdd rb (idx * 16)) buf""")
R("""    let b = mtMcuBuf + slot * 4096
    let hl = if cls = mtUni then 48 else 64
    let total = hl + len
    memzero b hl
    let seq = mtNextSeq ()
    wr32le b (total ||| (2 <<< 23) ||| (0x20 <<< 25))
    wr32le (b + 4) ((1 <<< 16) ||| (1 <<< 31))
    wr16le (b + 32) (total - 32)
    ptrWrite8 (b + 37) 0xa0
    ptrWrite8 (b + 39) seq
    if cls = mtUni then
        wr16le (b + 34) cid
        ptrWrite8 (b + 43) (if setq = 1 then 7 else 3)
    else
        wr16le (b + 34) 0x8000
        if cls = mtExt then
            ptrWrite8 (b + 36) 0xED
            ptrWrite8 (b + 41) cid
            ptrWrite8 (b + 38) setq
            ptrWrite8 (b + 43) 1
        elif cls = mtCe then
            ptrWrite8 (b + 36) cid
            ptrWrite8 (b + 38) setq
        else
            ptrWrite8 (b + 36) cid
            ptrWrite8 (b + 38) 3
    memCopy (b + hl) mtScratch len
    mtEvtSeq <- -1
    mtMcuIdx <- mtTxPut 17 mtMcu mtMcuN slot b total""","""    let b = kAdd mtMcuBuf (slot * 4096)
    let hl = if cls = mtUni then 48 else 64
    let total = hl + len
    kZero b hl
    let seq = mtNextSeq ()
    kWr32 b 0 (total ||| (2 <<< 23) ||| (0x20 <<< 25))
    kWr32 b 4 ((1 <<< 16) ||| (1 <<< 31))
    kWr16le b 32 (total - 32)
    kWr8 b 37 0xa0
    kWr8 b 39 seq
    if cls = mtUni then
        kWr16le b 34 cid
        kWr8 b 43 (if setq = 1 then 7 else 3)
    else
        kWr16le b 34 0x8000
        if cls = mtExt then
            kWr8 b 36 0xED
            kWr8 b 41 cid
            kWr8 b 38 setq
            kWr8 b 43 1
        elif cls = mtCe then
            kWr8 b 36 cid
            kWr8 b 38 setq
        else
            kWr8 b 36 cid
            kWr8 b 38 3
    kCopy (kAdd b hl) mtScratch len
    mtEvtSeq <- -1
    mtMcuIdx <- mtTxPut 17 mtMcu mtMcuN slot (dmaOfKva b) total""")
R("""let mtBegin () = memzero mtScratch 2048
let mtP8 (o: int) (v: int) = ptrWrite8 (mtScratch + o) v
let mtP16 (o: int) (v: int) = wr16le (mtScratch + o) v
let mtP32 (o: int) (v: int) = wr32le (mtScratch + o) v
let mtPMac (o: int) (lo: int) (hi: int) = macPut (mtScratch + o) lo hi""","""let mtBegin () = kZero mtScratch 2048
let mtP8 (o: int) (v: int) = kWr8 mtScratch o v
let mtP16 (o: int) (v: int) = kWr16le mtScratch o v
let mtP32 (o: int) (v: int) = kWr32 mtScratch o v
let mtPMac (o: int) (lo: int) (hi: int) = kMacPut mtScratch o lo hi""")
R("let mtOnUnsolicited (eid: int) (p: int) (len: int) =","let mtOnUnsolicited (eid: int) (p: KPtr) (len: int) =")
R("        putd (rd32le (p + 8))","        putd (kRd32 p 8)")
R("""let mtOnEvent (b: int) (len: int) =
    let eid = rd8 (b + 28)
    let seq = rd8 (b + 29)
    let opt = rd8 (b + 30)
    if seq = 0 || (opt &&& 4) <> 0 then mtOnUnsolicited eid (b + 36) (len - 36)
    else
        let n = if len > 4096 then 4096 else len
        memCopy mtEvt b n""","""let mtOnEvent (b: KPtr) (len: int) =
    let eid = kRd8 b 28
    let seq = kRd8 b 29
    let opt = kRd8 b 30
    if seq = 0 || (opt &&& 4) <> 0 then mtOnUnsolicited eid (kAdd b 36) (len - 36)
    else
        let n = if len > 4096 then 4096 else len
        kCopy mtEvt b n""")
R("""let mtPrintBss (f: int) (len: int) (chan: int) (rssi: int) =
    let lo = macLoAt (f + 16)
    let hi = macHiAt (f + 16)
    let mutable seen = 0
    let mutable i = 0
    while i < mtSeenN do
        if ptrRead64 (mtSeenTab + i * 8) = (lo ||| (hi <<< 32)) then seen <- 1
        i <- i + 1
    if seen = 0 && mtSeenN < 500 then
        ptrWrite64 (mtSeenTab + mtSeenN * 8) (lo ||| (hi <<< 32))""","""let mtPrintBss (f: KPtr) (len: int) (chan: int) (rssi: int) =
    let lo = kMacLo f 16
    let hi = kMacHi f 16
    let key = (int64 lo &&& 0xFFFFFFFFL) ||| (int64 hi <<< 32)
    let mutable seen = 0
    let mutable i = 0
    while i < mtSeenN do
        if kRd64 mtSeenTab (i * 8) = key then seen <- 1
        i <- i + 1
    if seen = 0 && mtSeenN < 500 then
        kWr64 mtSeenTab (mtSeenN * 8) key""")
R("""        let ie = ieFind (f + 36) (len - 36) ieSsid
        if ie <> 0 then
            putS " ssid '"
            putBytesStr (ie + 2) (rd8 (ie + 1))""","""        let ie = ieFindK (kAdd f 36) (len - 36) ieSsid
        if ie <> kptrNull then
            putS " ssid '"
            kPutBytesStr (kAdd ie 2) (kRd8 ie 1)""")
R("""        let h = ptrRead64 (mtTxTok + tok * 8)
        let c = ptrRead64 (mtTxTok + 2048 + tok * 8)
        if h <> 0 then
            if h > 0 then bufRelease h
            ptrWrite64 (mtTxTok + tok * 8) 0
            if mtTxFree > 0 then mtTxFree <- mtTxFree - 1
            if ok = 1 then mtTxOk <- mtTxOk + 1 else mtTxFail <- mtTxFail + 1
        ptrWrite64 (mtTxTok + 2048 + tok * 8) 0""","""        let h = int (kRd64 mtTxTok (tok * 8))
        let c = int (kRd64 mtTxTok (2048 + tok * 8))
        if h <> 0 then
            if h > 0 then bufRelease h
            kWr64 mtTxTok (tok * 8) 0L
            if mtTxFree > 0 then mtTxFree <- mtTxFree - 1
            if ok = 1 then mtTxOk <- mtTxOk + 1 else mtTxFail <- mtTxFail + 1
        kWr64 mtTxTok (2048 + tok * 8) 0L""")
R("""let mtOnTxFree (b: int) (len: int) =
    let mutable o = 8
    while o + 4 <= len do
        let d = rd32le (b + o)""","""let mtOnTxFree (b: KPtr) (len: int) =
    let mutable o = 8
    while o + 4 <= len do
        let d = kRd32 b o""")
R("""let mtRxMgmt (f: int) (flen: int) (band: int) (chan: int) (rssi: int) (dec: int) =
    if mtEvtRing <> 0 then
        let h = wfMsgAlloc wfkRxMgmt flen
        if h > 0 then
            memCopy (wfTailAddr h) f flen
            if dec = 1 then ptrWrite8 (wfTailAddr h + 1) (rd8 (f + 1) &&& ~~~0x40)
            let mutable m = structAt<WfRxMgmt> (wfBody h)""","""let mtRxMgmt (f: KPtr) (flen: int) (band: int) (chan: int) (rssi: int) (dec: int) =
    if mtEvtRing <> 0 then
        let h = wfMsgAlloc wfkRxMgmt flen
        if h > 0 then
            kCopy (wfTailK h) f flen
            if dec = 1 then kWr8 (wfTailK h) 1 (kRd8 f 1 &&& ~~~0x40)
            let mutable m = kStruct<WfRxMgmt> (wfBodyK h)""")
R("""        let st = rd8 f
        if (st = fcBeacon || st = fcProbeResp) && mtSeenTab <> 0 then""","""        let st = kRd8 f 0
        if (st = fcBeacon || st = fcProbeResp) && mtSeenTab <> kptrNull then""")
R("""let mtRxEth (e: int) (elen: int) =
    let et = rd16be (e + 12)
    if et = 0x888E then
        let h = wfMsgAlloc wfkRxEapol elen
        if h > 0 then
            memCopy (wfTailAddr h) e elen
            let mutable m = structAt<WfEapol> (wfBody h)""","""let mtRxEth (e: KPtr) (elen: int) =
    let et = kRd16be e 12
    if et = 0x888E then
        let h = wfMsgAlloc wfkRxEapol elen
        if h > 0 then
            kCopy (wfTailK h) e elen
            let mutable m = kStruct<WfEapol> (wfBodyK h)""")
R("            memCopy (ndFrame h) e elen\n","            kCopy (wfNdFrameK h) e elen\n")
R("""let mtRxData80211 (f: int) (flen: int) (dec: int) =
    let fc1 = rd8 (f + 1)
    let sub = (rd8 f >>> 4) &&& 0xF
    let hl = if sub &&& 8 <> 0 then 26 else 24
    if (fc1 &&& 3) = 2 && (sub &&& 4) = 0 && (fc1 &&& 0x40 = 0 || dec = 1) then
        let p = f + hl
        let plen = flen - hl
        if plen >= 8 && llcSnapOk p = 1 then
            let e = mtScratch + 2048
            if plen - 8 + 14 <= 2048 then
                memCopy e (f + 4) 6
                memCopy (e + 6) (f + 16) 6
                memCopy (e + 12) (p + 6) (plen - 6)""","""let mtRxData80211 (f: KPtr) (flen: int) (dec: int) =
    let fc1 = kRd8 f 1
    let sub = (kRd8 f 0 >>> 4) &&& 0xF
    let hl = if sub &&& 8 <> 0 then 26 else 24
    if (fc1 &&& 3) = 2 && (sub &&& 4) = 0 && (fc1 &&& 0x40 = 0 || dec = 1) then
        let p = kAdd f hl
        let plen = flen - hl
        if plen >= 8 && kLlcSnapOk p = 1 then
            let e = kAdd mtScratch 2048
            if plen - 8 + 14 <= 2048 then
                kCopy e (kAdd f 4) 6
                kCopy (kAdd e 6) (kAdd f 16) 6
                kCopy (kAdd e 12) (kAdd p 6) (plen - 6)""")
R("""let mtOnRxFrame (b: int) (len: int) =
    let d1 = rd32le (b + 4)
    let d2 = rd32le (b + 8)
    let d3 = rd32le (b + 12)""","""let mtOnRxFrame (b: KPtr) (len: int) =
    let d1 = kRd32 b 4
    let d2 = kRd32 b 8
    let d3 = kRd32 b 12""")
R("    let rcpi = if g3 = 1 then rd8 (b + o + 4) else 0","    let rcpi = if g3 = 1 then kRd8 b (o + 4) else 0")
R("    let f = b + o\n    let flen = len - o","    let f = kAdd b o\n    let flen = len - o")
R("            let ftype = (rd8 f >>> 2) &&& 3","            let ftype = (kRd8 f 0 >>> 2) &&& 3")
R("""let mtOnRx2 (b: int) (len: int) =
    let t = (rd32le b >>> 27) &&& 0x1F""","""let mtOnRx2 (b: KPtr) (len: int) =
    let t = (kRd32 b 0 >>> 27) &&& 0x1F""")
R("""let mtRxReap (ring: int) (d: int) (bufs: int) (n: int) (idx: int) =""","""let mtRxReap (ring: int) (d: KPtr) (bufs: KPtr) (n: int) (idx: int) =""")
R("""        let dd = d + i * 16
        let ctrl = rd32le (dd + 4)""","""        let dd = kAdd d (i * 16)
        let ctrl = kRd32 dd 4""")
R("""            let b = bufs + i * mtRxBuf
            if ring = 2 then mtOnRx2 b len else mtOnEvent b len
            mtDescSet dd b (mtRxBuf <<< 16)""","""            let b = kAdd bufs (i * mtRxBuf)
            if ring = 2 then mtOnRx2 b len else mtOnEvent b len
            mtDescSet dd (dmaOfKva b) (mtRxBuf <<< 16)""")
R("    if st <> 0 && st <> mtM32 then","    if st <> 0 && not (wfAllOnes32 st) then")
R("""    let deadline = cpuRdtsc () + wfMs ms
    mtService ()
    while not (cond ()) && cpuRdtsc () < deadline do
        let _ = sync (WaitFlag mtFlag) (wfMs 2)""","""    let deadline = int64 (cpuRdtsc ()) + wfMsL ms
    mtService ()
    while not (cond ()) && int64 (cpuRdtsc ()) < deadline do
        let _ = sync (WaitFlag (wfKInt mtFlag)) (wfMs 2)""")
R("let mtEvtStatus () = rd8 (mtEvt + 32)","let mtEvtStatus () = kRd8 mtEvt 32")
R("let mtScatter (src: int) (len: int) =","let mtScatter (src: KPtr) (len: int) =")
R("mtTxPut 16 mtFwdl mtFwdlN mtFwdlIdx (src + off) n","mtTxPut 16 mtFwdl mtFwdlN mtFwdlIdx (dmaOfKva (kAdd src off)) n")
R("let mtDlRegion (cid: int) (addr: int) (len: int) (mode: int) (src: int) =","let mtDlRegion (cid: int) (addr: int) (len: int) (mode: int) (src: KPtr) =")
R("""let mtLoadPatch (h: int) =
    let p = bufAddr h""","""let mtLoadPatch (h: int) =
    let p = bufAddrK (bufH h)""")
R("""            let n = rd32be (p + 0x2c)""","""            let n = kRd32be p 0x2c""")
R("""                let s = p + 0x60 + 64 * i
                if (rd32be s &&& 0xFFFF) = 2 then
                    let offs = rd32be (s + 4)
                    let addr = rd32be (s + 12)
                    let len = rd32be (s + 16)
                    let key = rd32be (s + 20)""","""                let s = kAdd p (0x60 + 64 * i)
                if (kRd32be s 0 &&& 0xFFFF) = 2 then
                    let offs = kRd32be s 4
                    let addr = kRd32be s 12
                    let len = kRd32be s 16
                    let key = kRd32be s 20""")
R("ok <- mtDlRegion 0x05 addr len mode (p + offs)","ok <- mtDlRegion 0x05 addr len mode (kAdd p offs)")
R("""let mtLoadRam (h: int) =
    let p = bufAddr h
    let size = bufLen h
    let tr = p + size - 36
    let n = rd8 (tr + 2)""","""let mtLoadRam (h: int) =
    let p = bufAddrK (bufH h)
    let size = bufLen h
    let tr = kAdd p (size - 36)
    let n = kRd8 tr 2""")
R("""        let r = tr - (n - i) * 40
        let addr = rd32le (r + 16)
        let len = rd32le (r + 20)
        let fs = rd8 (r + 24)""","""        let r = kAdd tr (-(n - i) * 40)
        let addr = kRd32 r 16
        let len = kRd32 r 20
        let fs = kRd8 r 24""")
R("ok <- mtDlRegion 0x01 addr len mode (p + off)","ok <- mtDlRegion 0x01 addr len mode (kAdd p off)")
R("""        let p = mtEvt + 36
        let cnt = rd16le p""","""        let p = kAdd mtEvt 36
        let cnt = kRd16le p 0""")
R("""            let t = rd32le (p + o)
            let l = rd32le (p + o + 4)
            if t = 7 then
                mtMacLo <- macLoAt (p + o + 8)
                mtMacHi <- macHiAt (p + o + 8)""","""            let t = kRd32 p o
            let l = kRd32 p (o + 4)
            if t = 7 then
                mtMacLo <- kMacLo p (o + 8)
                mtMacHi <- kMacHi p (o + 8)""")
R("(if rd8 (mtEvt + 36) = 1 then 0 else 1)","(if kRd8 mtEvt 36 = 1 then 0 else 1)")
R("let mtScanStart (bands: int) (ssid: int) (ssidLen: int) =","let mtScanStart (bands: int) (ssid: KPtr) (ssidLen: int) =")
R("    memzero mtScratch 1200\n","    kZero mtScratch 1200\n")
R("        memCopy (mtScratch + 12) ssid ssidLen","        kCopy (kAdd mtScratch 12) ssid ssidLen")
R("let mtKey (wcid: int) (cipher: int) (idx: int) (key: int) (klen: int) (del: int) =","let mtKey (wcid: int) (cipher: int) (idx: int) (key: KPtr) (klen: int) (del: int) =")
R("    memCopy (mtScratch + 20) key klen","    kCopy (kAdd mtScratch 20) key klen")
R("let mtSecKey (cipher: int) (idx: int) (flags: int) (key: int) (klen: int) =","let mtSecKey (cipher: int) (idx: int) (flags: int) (key: KPtr) (klen: int) =")
R("""let mtTxFrame (fmt: int) (f: int) (len: int) (h: int) (cookie: int) (mgmt: int) (protect: int) =
    let mutable tok = 0
    let mutable i = 1
    while tok = 0 && i < 256 do
        if ptrRead64 (mtTxTok + i * 8) = 0 then tok <- i""","""let mtTxFrame (fmt: int) (f: KPtr) (len: int) (h: int) (cookie: int) (mgmt: int) (protect: int) =
    let mutable tok = 0
    let mutable i = 1
    while tok = 0 && i < 256 do
        if kRd64 mtTxTok (i * 8) = 0L then tok <- i""")
R("""        let t = mtTx0Buf + slot * 128
        memzero t 64
        let q = if mgmt = 1 then 0x10 else 0
        wr32le t ((len + 32) ||| (q <<< 25))
        let hl = if fmt = 2 then 24 else 0
        wr32le (t + 4) (""","""        let t = kAdd mtTx0Buf (slot * 128)
        kZero t 64
        let q = if mgmt = 1 then 0x10 else 0
        kWr32 t 0 ((len + 32) ||| (q <<< 25))
        let hl = if fmt = 2 then 24 else 0
        kWr32 t 4 (""")
R("""            let fc = rd8 f
            wr32le (t + 8) (""","""            let fc = kRd8 f 0
            kWr32 t 8 (""")
R("            wr32le (t + 24) (","            kWr32 t 24 (")
R("""        wr32le (t + 12) ((if protect = 1 then 2 else 0) ||| (15 <<< 11))
        wr16le (t + 32) (tok ||| 0x8000)
        wr32le (t + 40) (f &&& mtM32)
        wr16le (t + 44) (len ||| 0x8000)
        ptrWrite64 (mtTxTok + tok * 8) (if h > 0 then h else -1)
        ptrWrite64 (mtTxTok + 2048 + tok * 8) cookie
        mtTxFree <- mtTxFree + 1
        mtTx0Idx <- mtTxPut 0 mtTx0 mtTxDataN slot t 64""","""        kWr32 t 12 ((if protect = 1 then 2 else 0) ||| (15 <<< 11))
        kWr16le t 32 (tok ||| 0x8000)
        kWr32 t 40 (int (dmaRaw (dmaOfKva f)))
        kWr16le t 44 (len ||| 0x8000)
        kWr64 mtTxTok (tok * 8) (int64 (if h > 0 then h else -1))
        kWr64 mtTxTok (2048 + tok * 8) (int64 cookie)
        mtTxFree <- mtTxFree + 1
        mtTx0Idx <- mtTxPut 0 mtTx0 mtTxDataN slot (dmaOfKva t) 64""")
R("""let mtTxMgmt (h: int) (f: int) (len: int) (cookie: int) (protect: int) =
    // the model numbers only QoS data: give non-QoS frames a sequence number
    wr16le (f + 22) ((mtTxSeq &&& 0xFFF) <<< 4)""","""let mtTxMgmt (h: int) (f: KPtr) (len: int) (cookie: int) (protect: int) =
    // the model numbers only QoS data: give non-QoS frames a sequence number
    kWr16le f 22 ((mtTxSeq &&& 0xFFF) <<< 4)""")
R("    let b = wfBody h\n    if k = wfkScan then","    let b = wfBodyK h\n    if k = wfkScan then")
import re
s=re.sub(r"structAt<(\w+)> b\b", r"kStruct<\1> b", s)
R("mtScanStart bands (wfTailAddr h) m.ssidLen","mtScanStart bands (wfTailK h) m.ssidLen")
R("if prot = 1 then ptrWrite8 (wfTailAddr h + 1) (rd8 (wfTailAddr h + 1) ||| 0x40)","if prot = 1 then kWr8 (wfTailK h) 1 (kRd8 (wfTailK h) 1 ||| 0x40)")
R("mtTxMgmt h (wfTailAddr h) len cookie prot","mtTxMgmt h (wfTailK h) len cookie prot")
R("mtTxFrame 0 (wfTailAddr h) e.len h cookie 0 mtPtk","mtTxFrame 0 (wfTailK h) e.len h cookie 0 mtPtk")
R("mtSecKey m.cipher m.keyIdx m.flags (wfTailAddr h) m.keyLen","mtSecKey m.cipher m.keyIdx m.flags (wfTailK h) m.keyLen")
R("elif mtTxFrame 0 (ndFrame h) len h 0 0 mtPtk = 0","elif mtTxFrame 0 (wfNdFrameK h) len h 0 0 mtPtk = 0")
R("    Choose(Wrap(WaitFlag mtFlag, fun _ -> 2),","    Choose(Wrap(WaitFlag (wfKInt mtFlag), fun _ -> 2),")
R("""    mtSeenTab <- wfDmaK 4096
    mtSeenN <- 0
    mtScanStart (wfCapBand2 ||| wfCapBand5 ||| wfCapBand6) 0 0 |> ignore""","""    mtSeenTab <- wfDmaK 4096
    mtSeenN <- 0
    mtScanStart (wfCapBand2 ||| wfCapBand5 ||| wfCapBand6) kptrNull 0 |> ignore""")
R("""        let mutable pg = 0
        while pg < 0x100000 do
            pageMapIdentity4k (phys + pg) |> ignore
            pg <- pg + 4096
        mtBar <- phys""","""        let mutable pg = 0
        while pg < 0x100000 do
            pageMapIdentity4k (int (phys + int64 pg)) |> ignore
            pg <- pg + 4096
        mtBar <- mmioOf phys""")
open('mt7922.fs','w').write(s)
