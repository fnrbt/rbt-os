import re
s=open('iwl.fs').read()
def R(a,b,many=False):
    global s
    n=s.count(a)
    assert n>=1, ("MISSING",a[:100])
    if not many: assert n==1, (n,a[:100])
    s=s.replace(a,b)
R("// proc; frames in flight are bufs.\n","// proc; frames in flight are bufs.\n// int32-clean (os/addr.fs): BAR = MmioBase, DMA areas = KPtr (identity-mapped, programmed\n// as DmaAddr), ring items / buf handles stay int until M6.\n")
R("let iwlVector = 0x78\nlet iwlMask32 = (1 <<< 32) - 1\n","let iwlVector = 0x78\n")
R("let mutable iwlBar = 0\nlet mutable iwlFlag = 0 ","let mutable iwlBar : MmioBase = mmioOf 0L\nlet mutable iwlFlag : KPtr = kptrNull ")
for v in ["iwlSecTab","iwlImlAddr","iwlCtxt","iwlPrphInfo","iwlScratch","iwlIml","iwlPnvmDma","iwlRxFree","iwlRxUsed","iwlRxStts","iwlRbTab","iwlCmdTfd","iwlCmdBufs","iwlCmdScratch","iwlResp","iwlTxTfd","iwlTxBc","iwlTxHdr","iwlTxSlotBuf","iwlCmdVerTab","iwlSeenTab"]:
    pat=re.compile(r"^let mutable %s = 0( *)(.*)$"%v, re.M)
    assert len(pat.findall(s))==1, v
    s=pat.sub(lambda m: "let mutable %s : KPtr = kptrNull%s"%(v,("  "+m.group(2)) if m.group(2) else ""), s)
R("""let iwlR (off: int) = ptrRead32 (iwlBar + off) &&& iwlMask32
let iwlW (off: int) (v: int) = ptrWrite32 (iwlBar + off) (v &&& iwlMask32)
let iwlW64 (off: int) (v: int) =
    iwlW off (v &&& iwlMask32)
    iwlW (off + 4) ((v >>> 32) &&& iwlMask32)""","""let iwlR (off: int) = mmioRd32 iwlBar off
let iwlW (off: int) (v: int) = mmioWr32 iwlBar off v
let iwlW64 (off: int) (d: DmaAddr) =
    iwlW off (int (dmaRaw d))
    iwlW (off + 4) (int (dmaRaw d >>> 32))
/// a DMA address field (64-bit) in a host structure
let iwlDmaPut (k: KPtr) (o: int) (p: KPtr) = kWr64 k o (dmaRaw (dmaOfKva p))""")
R("""let iwlDma (bytes: int) =
    let pages = (bytes + 4095) / 4096
    let p = pageAllocContiguous pages
    if p <> 0 then memzero p (pages * 4096)
    p
""","""let iwlDma (bytes: int) : KPtr = wfDmaK bytes
""")
R("""let iwlBarBase () =
    let lo = pciRead32 iwlBus iwlDev iwlFn 0x10 &&& iwlMask32
    if (lo &&& 6) = 4 then
        let hi = pciRead32 iwlBus iwlDev iwlFn 0x14 &&& iwlMask32
        (hi <<< 32) ||| (lo &&& ~~~0xF)
    else lo &&& ~~~0xF""","""let iwlBarBase () : int64 = wfBar64 (pciRead32 iwlBus iwlDev iwlFn 0x10) (pciRead32 iwlBus iwlDev iwlFn 0x14)""")
R("""// MSI ISR stub: set the flag word, wake its waiter, EOI.
let iwlWriteStub (stub: int) (flagAddr: int) =""","""// MSI ISR stub: set the flag word, wake its waiter, EOI.  (No closure call: RB freeze f.)
let iwlWriteStub (stub: KPtr) (flagAddr: int) =""")
R("        ptrWrite8 (stub + i) code.[i]","        kWr8 stub i code.[i]")
R("""    let page = pageAllocContiguous 1
    iwlFlag <- page
    if page <> 0 then
        memzero page 4096
        iwlWriteStub (page + 2048) page
        idtSetEntry iwlVector (page + 2048)""","""    let page = wfDmaK 4096
    iwlFlag <- page
    if page <> kptrNull then
        iwlWriteStub (kAdd page 2048) (wfKInt page)
        idtSetEntry iwlVector (wfKInt (kAdd page 2048))""")
R("""let iwlSecAddr (i: int) = ptrRead64 (iwlSecTab + i * 16)
let iwlSecLen (i: int) = ptrRead64 (iwlSecTab + i * 16 + 8)""","""let iwlSecAddr (i: int) : KPtr = kRdPtr iwlSecTab (i * 16)
let iwlSecLen (i: int) = int (kRd64 iwlSecTab (i * 16 + 8))""")
R("        if rd8 (iwlCmdVerTab + i) = cmd && rd8 (iwlCmdVerTab + i + 1) = grp then v <- rd8 (iwlCmdVerTab + i + 2)",
  "        if kRd8 iwlCmdVerTab i = cmd && kRd8 iwlCmdVerTab (i + 1) = grp then v <- kRd8 iwlCmdVerTab (i + 2)")
R("""    let bp = bufAddr h
    let size = bufLen h
    if size < 88 || rd32le bp <> 0 || rd32le (bp + 4) <> 0x0a4c5749 then 0""","""    let bp = bufAddrK (bufH h)
    let size = bufLen h
    if size < 88 || kRd32 bp 0 <> 0 || kRd32 bp 4 <> 0x0a4c5749 then 0""")
R("""            let t = rd32le (bp + off)
            let l = rd32le (bp + off + 4)
            let d = bp + off + 8
            if t = 19 && iwlSecCount < 250 then
                let so = rd32le d
                ptrWrite64 (iwlSecTab + iwlSecCount * 16) (d + 4)
                ptrWrite64 (iwlSecTab + iwlSecCount * 16 + 8) (if so = iwlSepLmac || so = iwlSepPaging then -1 else l - 4)""","""            let t = kRd32 bp off
            let l = kRd32 bp (off + 4)
            let d = kAdd bp (off + 8)
            if t = 19 && iwlSecCount < 250 then
                let so = kRd32 d 0
                kWrPtr iwlSecTab (iwlSecCount * 16) (kAdd d 4)
                kWr64 iwlSecTab (iwlSecCount * 16 + 8) (int64 (if so = iwlSepLmac || so = iwlSepPaging then -1 else l - 4))""")
R("            if t = 23 then iwlPhySku <- rd32le d","            if t = 23 then iwlPhySku <- kRd32 d 0")
R("""            let p = iwlDma len
            memCopy p (iwlSecAddr i) len
            ptrWrite64 (iwlScratch + arrOff + 8 * n) p""","""            let p = iwlDma len
            kCopy p (iwlSecAddr i) len
            iwlDmaPut iwlScratch (arrOff + 8 * n) p""")
R("""let iwlRbAddr (rbid: int) = ptrRead64 (iwlRbTab + (rbid - 1) * 8)""","""let iwlRbAddr (rbid: int) : KPtr = kRdPtr iwlRbTab ((rbid - 1) * 8)""")
R("""    let e = iwlRxFree + (iwlRxWrite &&& (iwlRxN - 1)) * 16
    ptrWrite64 e rbid
    ptrWrite64 (e + 8) (iwlRbAddr rbid)""","""    let e = kAdd iwlRxFree ((iwlRxWrite &&& (iwlRxN - 1)) * 16)
    kWr64 e 0 (int64 rbid)
    iwlDmaPut e 8 (iwlRbAddr rbid)""")
R("""        let rb = pageAlloc ()
        ptrWrite64 (iwlRbTab + i * 8) rb""","""        let rb = pageAllocK ()
        kWrPtr iwlRbTab (i * 8) rb""")
R("""let iwlTfdSet (tfd: int) (n: int) =
    memzero tfd iwlTfdBytes
    wr16le tfd n

let iwlTfdTb (tfd: int) (i: int) (addr: int) (len: int) =
    let o = tfd + 2 + i * 10
    wr16le o len
    ptrWrite32 (o + 2) (addr &&& iwlMask32)
    ptrWrite32 (o + 6) ((addr >>> 32) &&& iwlMask32)""","""let iwlTfdSet (tfd: KPtr) (n: int) =
    kZero tfd iwlTfdBytes
    kWr16le tfd 0 n

let iwlTfdTb (tfd: KPtr) (i: int) (buf: KPtr) (len: int) =
    let o = 2 + i * 10
    let a = dmaRaw (dmaOfKva buf)
    kWr16le tfd o len
    kWr32 tfd (o + 2) (int a)
    kWr32 tfd (o + 6) (int (a >>> 32))""")
R("""    let b = iwlCmdBufs + slot * 4096
    ptrWrite8 b cmd
    ptrWrite8 (b + 1) grp
    wr16le (b + 2) slot
    wr16le (b + 4) len
    ptrWrite8 (b + 6) 0
    ptrWrite8 (b + 7) 0
    memCopy (b + 8) iwlCmdScratch len
    let total = 8 + len
    let tfd = iwlCmdTfd + slot * iwlTfdBytes
    if total > 20 then
        iwlTfdSet tfd 2
        iwlTfdTb tfd 0 b 20
        iwlTfdTb tfd 1 (b + 20) (total - 20)""","""    let b = kAdd iwlCmdBufs (slot * 4096)
    kWr8 b 0 cmd
    kWr8 b 1 grp
    kWr16le b 2 slot
    kWr16le b 4 len
    kWr8 b 6 0
    kWr8 b 7 0
    kCopy (kAdd b 8) iwlCmdScratch len
    let total = 8 + len
    let tfd = kAdd iwlCmdTfd (slot * iwlTfdBytes)
    if total > 20 then
        iwlTfdSet tfd 2
        iwlTfdTb tfd 0 b 20
        iwlTfdTb tfd 1 (kAdd b 20) (total - 20)""")
R("""let iwlCmdBegin () = memzero iwlCmdScratch 2048
let iwlP32 (o: int) (v: int) = wr32le (iwlCmdScratch + o) v
let iwlP16 (o: int) (v: int) = wr16le (iwlCmdScratch + o) v
let iwlP8 (o: int) (v: int) = ptrWrite8 (iwlCmdScratch + o) v
let iwlPMac (o: int) (lo: int) (hi: int) = macPut (iwlCmdScratch + o) lo hi
let iwlPMemcpy (o: int) (src: int) (n: int) = memCopy (iwlCmdScratch + o) src n""","""let iwlCmdBegin () = kZero iwlCmdScratch 2048
let iwlP32 (o: int) (v: int) = kWr32 iwlCmdScratch o v
let iwlP16 (o: int) (v: int) = kWr16le iwlCmdScratch o v
let iwlP8 (o: int) (v: int) = kWr8 iwlCmdScratch o v
let iwlPMac (o: int) (lo: int) (hi: int) = kMacPut iwlCmdScratch o lo hi
let iwlPMemcpy (o: int) (src: KPtr) (n: int) = kCopy (kAdd iwlCmdScratch o) src n""")
R("""let iwlPrintBss (f: int) (len: int) (chan: int) (rssi: int) =
    let lo = macLoAt (f + 16)
    let hi = macHiAt (f + 16)
    let mutable seen = 0
    let mutable i = 0
    while i < iwlSeenN do
        if ptrRead64 (iwlSeenTab + i * 8) = (lo ||| (hi <<< 32)) then seen <- 1
        i <- i + 1
    if seen = 0 && iwlSeenN < 500 then
        ptrWrite64 (iwlSeenTab + iwlSeenN * 8) (lo ||| (hi <<< 32))""","""let iwlPrintBss (f: KPtr) (len: int) (chan: int) (rssi: int) =
    let lo = kMacLo f 16
    let hi = kMacHi f 16
    let key = (int64 lo &&& 0xFFFFFFFFL) ||| (int64 hi <<< 32)
    let mutable seen = 0
    let mutable i = 0
    while i < iwlSeenN do
        if kRd64 iwlSeenTab (i * 8) = key then seen <- 1
        i <- i + 1
    if seen = 0 && iwlSeenN < 500 then
        kWr64 iwlSeenTab (iwlSeenN * 8) key""")
R("""        let ie = ieFind (f + 36) (len - 36) ieSsid
        if ie <> 0 then
            putS " ssid '"
            putBytesStr (ie + 2) (rd8 (ie + 1))""","""        let ie = ieFindK (kAdd f 36) (len - 36) ieSsid
        if ie <> kptrNull then
            putS " ssid '"
            kPutBytesStr (kAdd ie 2) (kRd8 ie 1)""")
R("""let iwlRxMgmt (f: int) (len: int) (band: int) (chan: int) (rssi: int) (status: int) =
    let prot = rd8 (f + 1) &&& 0x40""","""let iwlRxMgmt (f: KPtr) (len: int) (band: int) (chan: int) (rssi: int) (status: int) =
    let prot = kRd8 f 1 &&& 0x40""")
R("""                let t = wfTailAddr h
                memCopy t f 24
                memCopy (t + 24) (f + 24 + skip) (flen - 24)
                if prot <> 0 then ptrWrite8 (t + 1) (rd8 (t + 1) &&& ~~~0x40)
                let mutable m = structAt<WfRxMgmt> (wfBody h)""","""                let t = wfTailK h
                kCopy t f 24
                kCopy (kAdd t 24) (kAdd f (24 + skip)) (flen - 24)
                if prot <> 0 then kWr8 t 1 (kRd8 t 1 &&& ~~~0x40)
                let mutable m = kStruct<WfRxMgmt> (wfBodyK h)""")
R("""            let st = rd8 f
            if (st = fcBeacon || st = fcProbeResp) && iwlSeenTab <> 0 then""","""            let st = kRd8 f 0
            if (st = fcBeacon || st = fcProbeResp) && iwlSeenTab <> kptrNull then""")
R("""let iwlRxDataFrame (f: int) (len: int) (status: int) =
    let fc = rd8 f
    let fc1 = rd8 (f + 1)""","""let iwlRxDataFrame (f: KPtr) (len: int) (status: int) =
    let fc = kRd8 f 0
    let fc1 = kRd8 f 1""")
R("""        let p = f + hl + (if prot <> 0 then 8 else 0)
        let plen = len - (p - f)
        if plen < 8 || llcSnapOk p = 0 then iwlRxDrop <- iwlRxDrop + 1
        else
            let et = rd16be (p + 6)""","""        let po = hl + (if prot <> 0 then 8 else 0)
        let p = kAdd f po
        let plen = len - po
        if plen < 8 || kLlcSnapOk p = 0 then iwlRxDrop <- iwlRxDrop + 1
        else
            let et = kRd16be p 6""")
R("""                    let t = wfTailAddr h
                    memCopy t (f + 4) 6
                    memCopy (t + 6) (f + 16) 6
                    memCopy (t + 12) (p + 6) (plen - 6)
                    let mutable m = structAt<WfEapol> (wfBody h)""","""                    let t = wfTailK h
                    kCopy t (kAdd f 4) 6
                    kCopy (kAdd t 6) (kAdd f 16) 6
                    kCopy (kAdd t 12) (kAdd p 6) (plen - 6)
                    let mutable m = kStruct<WfEapol> (wfBodyK h)""")
R("""                    let t = ndFrame h
                    memCopy t (f + 4) 6
                    memCopy (t + 6) (f + 16) 6
                    memCopy (t + 12) (p + 6) (plen - 6)""","""                    let t = wfNdFrameK h
                    kCopy t (kAdd f 4) 6
                    kCopy (kAdd t 6) (kAdd f 16) 6
                    kCopy (kAdd t 12) (kAdd p 6) (plen - 6)""")
R("""let iwlOnRxMpdu (pl: int) (plen: int) =
    let mlen = rd16le pl
    let status = rd32le (pl + 12)
    let band = iwlBandOf ((rd8 (pl + 7) >>> 6) &&& 3)
    let chan = rd8 (pl + 42)
    let rssi = 0 - rd8 (pl + 40)
    let f = pl + 64
    if mlen >= 24 && 64 + mlen <= plen && (status &&& 1) <> 0 then
        let ftype = (rd8 f >>> 2) &&& 3""","""let iwlOnRxMpdu (pl: KPtr) (plen: int) =
    let mlen = kRd16le pl 0
    let status = kRd32 pl 12
    let band = iwlBandOf ((kRd8 pl 7 >>> 6) &&& 3)
    let chan = kRd8 pl 42
    let rssi = 0 - kRd8 pl 40
    let f = kAdd pl 64
    if mlen >= 24 && 64 + mlen <= plen && (status &&& 1) <> 0 then
        let ftype = (kRd8 f 0 >>> 2) &&& 3""")
R("""let iwlSlotBuf (slot: int) = ptrRead64 (iwlTxSlotBuf + slot * 8)
let iwlSlotCookie (slot: int) = ptrRead64 (iwlTxSlotBuf + 2048 + slot * 8)""","""let iwlSlotBuf (slot: int) = int (kRd64 iwlTxSlotBuf (slot * 8))
let iwlSlotCookie (slot: int) = int (kRd64 iwlTxSlotBuf (2048 + slot * 8))""")
R("""let iwlOnTxResp (seq: int) (pl: int) =
    let slot = seq &&& (iwlTxN - 1)
    let st = rd16le (pl + 40) &&& 0xFF""","""let iwlOnTxResp (seq: int) (pl: KPtr) =
    let slot = seq &&& (iwlTxN - 1)
    let st = kRd16le pl 40 &&& 0xFF""")
R("""    ptrWrite64 (iwlTxSlotBuf + slot * 8) 0
    let c = iwlSlotCookie slot
    ptrWrite64 (iwlTxSlotBuf + 2048 + slot * 8) 0""","""    kWr64 iwlTxSlotBuf (slot * 8) 0L
    let c = iwlSlotCookie slot
    kWr64 iwlTxSlotBuf (2048 + slot * 8) 0L""")
R("""let iwlOnAlive (pl: int) =
    let st = rd16le pl
    iwlSkuA <- rd32le (pl + 116)
    iwlSkuB <- rd32le (pl + 120)
    iwlSkuC <- rd32le (pl + 124)""","""let iwlOnAlive (pl: KPtr) =
    let st = kRd16le pl 0
    iwlSkuA <- kRd32 pl 116
    iwlSkuB <- kRd32 pl 120
    iwlSkuC <- kRd32 pl 124""")
R("""    putd (rd32le (pl + 4))
    putc 46
    putx32 (rd32le (pl + 8))""","""    putd (kRd32 pl 4)
    putc 46
    putx32 (kRd32 pl 8)""")
R("let iwlOnNotif (grp: int) (cmd: int) (pl: int) (plen: int) =","let iwlOnNotif (grp: int) (cmd: int) (pl: KPtr) (plen: int) =")
R("        iwlScanStatus <- rd8 (pl + 6)","        iwlScanStatus <- kRd8 pl 6")
R("        iwlSessionStarted <- rd32le (pl + 8)","        iwlSessionStarted <- kRd32 pl 8")
R("""let iwlRxPacket (p: int) =
    let lnf = rd32le p
    let size = lnf &&& 0x3FFF
    if size >= 4 && size <= 4088 then
        iwlRxPkts <- iwlRxPkts + 1
        let cmd = rd8 (p + 4)
        let grp = rd8 (p + 5)
        let seq = rd16le (p + 6)
        let pl = p + 8""","""let iwlRxPacket (p: KPtr) =
    let lnf = kRd32 p 0
    let size = lnf &&& 0x3FFF
    if size >= 4 && size <= 4088 then
        iwlRxPkts <- iwlRxPkts + 1
        let cmd = kRd8 p 4
        let grp = kRd8 p 5
        let seq = kRd16le p 6
        let pl = kAdd p 8""")
R("                memCopy iwlResp pl n","                kCopy iwlResp pl n")
R("""    let closed = rd16le iwlRxStts &&& 0xFFF""","""    let closed = kRd16le iwlRxStts 0 &&& 0xFFF""")
R("""        let cd = iwlRxUsed + (iwlRxRead &&& (iwlRxN - 1)) * 32
        let rbid = rd16le (cd + 4)""","""        let cd = kAdd iwlRxUsed ((iwlRxRead &&& (iwlRxN - 1)) * 32)
        let rbid = kRd16le cd 4""")
R("    if st <> 0 && st <> iwlMask32 then","    if st <> 0 && not (wfAllOnes32 st) then")
R("""    let deadline = cpuRdtsc () + wfMs ms
    iwlService ()
    while not (cond ()) && cpuRdtsc () < deadline do
        let _ = sync (WaitFlag iwlFlag) (wfMs 2)""","""    let deadline = int64 (cpuRdtsc ()) + wfMsL ms
    iwlService ()
    while not (cond ()) && int64 (cpuRdtsc ()) < deadline do
        let _ = sync (WaitFlag (wfKInt iwlFlag)) (wfMs 2)""")
R("""    let c = iwlCtxt
    ptrWrite64 (c + 8) iwlPrphInfo
    ptrWrite64 (c + 16) iwlRxStts
    ptrWrite64 (c + 24) (iwlPrphInfo + 2048)
    ptrWrite64 (c + 32) (iwlPrphInfo + 3072)
    ptrWrite64 (c + 52) iwlCmdTfd
    ptrWrite64 (c + 60) iwlRxUsed
    wr16le (c + 68) 2                 // TFD_QUEUE_CB_SIZE(32) = log2(32) - 3
    wr16le (c + 70) iwlRxLog          // RX_QUEUE_CB_SIZE(256)
    ptrWrite64 (c + 88) iwlScratch
    wr32le (c + 96) 1660              // offsetofend(prph_scratch, dram.common)
    let s = iwlScratch
    wr16le s (iwlHwRev &&& 0xFFFF)    // version.mac_id
    wr16le (s + 2) 0
    wr16le (s + 4) (1668 / 4)         // sizeof(prph_scratch) / 4
    // control: RB_SIZE_4K | MTR_MODE | MTR_FORMAT_256B
    wr32le (s + 8) ((1 <<< 16) ||| (1 <<< 17) ||| (3 <<< 18))
    ptrWrite64 (s + 48) iwlRxFree     // rbd_cfg.free_rbd_addr""","""    let c = iwlCtxt
    iwlDmaPut c 8 iwlPrphInfo
    iwlDmaPut c 16 iwlRxStts
    iwlDmaPut c 24 (kAdd iwlPrphInfo 2048)
    iwlDmaPut c 32 (kAdd iwlPrphInfo 3072)
    iwlDmaPut c 52 iwlCmdTfd
    iwlDmaPut c 60 iwlRxUsed
    kWr16le c 68 2                    // TFD_QUEUE_CB_SIZE(32) = log2(32) - 3
    kWr16le c 70 iwlRxLog             // RX_QUEUE_CB_SIZE(256)
    iwlDmaPut c 88 iwlScratch
    kWr32 c 96 1660                   // offsetofend(prph_scratch, dram.common)
    let s = iwlScratch
    kWr16le s 0 (iwlHwRev &&& 0xFFFF) // version.mac_id
    kWr16le s 2 0
    kWr16le s 4 (1668 / 4)            // sizeof(prph_scratch) / 4
    // control: RB_SIZE_4K | MTR_MODE | MTR_FORMAT_256B
    kWr32 s 8 ((1 <<< 16) ||| (1 <<< 17) ||| (3 <<< 18))
    iwlDmaPut s 48 iwlRxFree          // rbd_cfg.free_rbd_addr""")
R("    memCopy iwlIml iwlImlAddr iwlImlLen","    kCopy iwlIml iwlImlAddr iwlImlLen")
R("    iwlW csrInt iwlMask32\n","    iwlW csrInt -1\n",many=True)
R("""    iwlW64 csrCtxtInfoAddr iwlCtxt
    iwlW64 csrImlDataAddr iwlIml""","""    iwlW64 csrCtxtInfoAddr (dmaOfKva iwlCtxt)
    iwlW64 csrImlDataAddr (dmaOfKva iwlIml)""")
R("""        let bp = bufAddr iwlPnvmBuf
        let size = bufLen iwlPnvmBuf""","""        let bp = bufAddrK (bufH iwlPnvmBuf)
        let size = bufLen iwlPnvmBuf""")
R("""            let t = rd32le (bp + off)
            let l = rd32le (bp + off + 4)
            let d = bp + off + 8
            if t = 64 then
                inSku <- if rd32le d = iwlSkuA && rd32le (d + 4) = iwlSkuB && rd32le (d + 8) = iwlSkuC then 1 else 0
            if t = 19 && inSku = 1 && l > 4 then
                memCopy (iwlPnvmDma + used) (d + 4) (l - 4)""","""            let t = kRd32 bp off
            let l = kRd32 bp (off + 4)
            let d = kAdd bp (off + 8)
            if t = 64 then
                inSku <- if kRd32 d 0 = iwlSkuA && kRd32 d 4 = iwlSkuB && kRd32 d 8 = iwlSkuC then 1 else 0
            if t = 19 && inSku = 1 && l > 4 then
                kCopy (kAdd iwlPnvmDma used) (kAdd d 4) (l - 4)""")
R("""            ptrWrite64 (iwlScratch + 16) iwlPnvmDma
            wr32le (iwlScratch + 24) used""","""            iwlDmaPut iwlScratch 16 iwlPnvmDma
            kWr32 iwlScratch 24 used""")
R("""    let macSku = rd32le (iwlResp + 8)
    let lar = rd32le (iwlResp + 20)""","""    let macSku = kRd32 iwlResp 8
    let lar = kRd32 iwlResp 20""")
R("    putd (rd32le (iwlResp + 24))","    putd (kRd32 iwlResp 24)")
R("""    let b = iwlCmdScratch + 616
    ptrWrite8 b 0x40
    let mutable i = 0
    while i < 6 do
        ptrWrite8 (b + 4 + i) 0xFF
        ptrWrite8 (b + 16 + i) 0xFF
        i <- i + 1
    macPut (b + 10) iwlMacLo iwlMacHi""","""    let b = kAdd iwlCmdScratch 616
    kWr8 b 0 0x40
    let mutable i = 0
    while i < 6 do
        kWr8 b (4 + i) 0xFF
        kWr8 b (16 + i) 0xFF
        i <- i + 1
    kMacPut b 10 iwlMacLo iwlMacHi""")
R("""    i <- 0
    while i < Array.length r2 do
        ptrWrite8 (b + 26 + i) r2.[i]
        i <- i + 1""","""    kBytesPut b 26 r2""")
R("""    i <- 0
    while i < Array.length r5 do
        ptrWrite8 (b + o5 + i) r5.[i]
        i <- i + 1""","""    kBytesPut b o5 r5""")
R("let iwlScanStart (bands: int) (ssid: int) (ssidLen: int) =","let iwlScanStart (bands: int) (ssid: KPtr) (ssidLen: int) =")
R("    if iwlTxTfd = 0 then","    if iwlTxTfd = kptrNull then")
R("""    memzero iwlTxTfd (iwlTxN * iwlTfdBytes)
    memzero iwlTxBc 4096""","""    kZero iwlTxTfd (iwlTxN * iwlTfdBytes)
    kZero iwlTxBc 4096""")
R("""    ptrWrite64 (iwlCmdScratch + 20) iwlTxBc
    ptrWrite64 (iwlCmdScratch + 28) iwlTxTfd""","""    iwlDmaPut iwlCmdScratch 20 iwlTxBc
    iwlDmaPut iwlCmdScratch 28 iwlTxTfd""")
R("        iwlTxQid <- rd16le iwlResp","        iwlTxQid <- kRd16le iwlResp 0")
R("""            ptrWrite64 (iwlTxSlotBuf + i * 8) 0
            ptrWrite64 (iwlTxSlotBuf + 2048 + i * 8) 0""","""            kWr64 iwlTxSlotBuf (i * 8) 0L
            kWr64 iwlTxSlotBuf (2048 + i * 8) 0L""")
R("let iwlTxQueue (hdr: int) (snapEt: int) (bodyAddr: int) (bodyLen: int) (h: int) (cookie: int) (rate: int) =",
  "let iwlTxQueue (hdr: KPtr) (snapEt: int) (bodyAddr: KPtr) (bodyLen: int) (h: int) (cookie: int) (rate: int) =")
R("""        let a = iwlTxHdr + slot * 128
        memzero a 128
        let snapLen = if snapEt <> 0 then 8 else 0
        let flen = 24 + snapLen + bodyLen
        ptrWrite8 a 0x1c
        ptrWrite8 (a + 1) 0
        wr16le (a + 2) ((iwlTxQid <<< 8) ||| slot)
        wr16le (a + 4) flen                              // tx_cmd_gen3.len
        wr16le (a + 6) (if rate <> 0 then 1 else 0)      // IWL_TX_FLAGS_CMD_RATE
        wr32le (a + 20) rate
        memCopy (a + 32) hdr 24
        // 802.11 sequence number (non-QoS: the driver assigns it)
        wr16le (a + 32 + 22) ((iwlTxSeqCtl &&& 0xFFF) <<< 4)
        iwlTxSeqCtl <- iwlTxSeqCtl + 1
        if snapEt <> 0 then
            ptrWrite8 (a + 96) 0xAA
            ptrWrite8 (a + 97) 0xAA
            ptrWrite8 (a + 98) 3
            wr16be (a + 102) snapEt
        let tfd = iwlTxTfd + slot * iwlTfdBytes""","""        let a = kAdd iwlTxHdr (slot * 128)
        kZero a 128
        let snapLen = if snapEt <> 0 then 8 else 0
        let flen = 24 + snapLen + bodyLen
        kWr8 a 0 0x1c
        kWr8 a 1 0
        kWr16le a 2 ((iwlTxQid <<< 8) ||| slot)
        kWr16le a 4 flen                                 // tx_cmd_gen3.len
        kWr16le a 6 (if rate <> 0 then 1 else 0)         // IWL_TX_FLAGS_CMD_RATE
        kWr32 a 20 rate
        kCopy (kAdd a 32) hdr 24
        // 802.11 sequence number (non-QoS: the driver assigns it)
        kWr16le a (32 + 22) ((iwlTxSeqCtl &&& 0xFFF) <<< 4)
        iwlTxSeqCtl <- iwlTxSeqCtl + 1
        if snapEt <> 0 then
            kWr8 a 96 0xAA
            kWr8 a 97 0xAA
            kWr8 a 98 3
            kWr16be a 102 snapEt
        let tfd = kAdd iwlTxTfd (slot * iwlTfdBytes)""")
R("""        iwlTfdTb tfd 1 (a + 20) (12 + 24)
        let mutable k = 2
        if snapLen > 0 then
            iwlTfdTb tfd k (a + 96) 8""","""        iwlTfdTb tfd 1 (kAdd a 20) (12 + 24)
        let mutable k = 2
        if snapLen > 0 then
            iwlTfdTb tfd k (kAdd a 96) 8""")
R("""        wr16le (iwlTxBc + slot * 2) (flen ||| (((filled + 63) / 64 - 1) <<< 14))
        ptrWrite64 (iwlTxSlotBuf + slot * 8) h
        ptrWrite64 (iwlTxSlotBuf + 2048 + slot * 8) cookie""","""        kWr16le iwlTxBc (slot * 2) (flen ||| (((filled + 63) / 64 - 1) <<< 14))
        kWr64 iwlTxSlotBuf (slot * 8) (int64 h)
        kWr64 iwlTxSlotBuf (2048 + slot * 8) (int64 cookie)""")
R("""let iwlTxEth (h: int) (f: int) (len: int) (et: int) (cookie: int) =
    let hd = iwlCmdScratch + 3072
    memzero hd 24
    ptrWrite8 hd 0x08
    ptrWrite8 (hd + 1) (if iwlPtk = 1 then 0x41 else 0x01)
    macPut (hd + 4) iwlBssidLo iwlBssidHi
    macPut (hd + 10) iwlMacLo iwlMacHi
    memCopy (hd + 16) f 6
    let rate = if et = 0x888E then iwlMgmtRate () else 0
    iwlTxQueue hd et (f + 14) (len - 14) h cookie rate""","""let iwlTxEth (h: int) (f: KPtr) (len: int) (et: int) (cookie: int) =
    let hd = kAdd iwlCmdScratch 3072
    kZero hd 24
    kWr8 hd 0 0x08
    kWr8 hd 1 (if iwlPtk = 1 then 0x41 else 0x01)
    kMacPut hd 4 iwlBssidLo iwlBssidHi
    kMacPut hd 10 iwlMacLo iwlMacHi
    kCopy (kAdd hd 16) f 6
    let rate = if et = 0x888E then iwlMgmtRate () else 0
    iwlTxQueue hd et (kAdd f 14) (len - 14) h cookie rate""")
R("let iwlSecKey (cipher: int) (idx: int) (flags: int) (key: int) (klen: int) (rsc: int) =","let iwlSecKey (cipher: int) (idx: int) (flags: int) (key: KPtr) (klen: int) (rsc: int64) =")
R("        ptrWrite64 (iwlCmdScratch + 64) rsc","        kWr64 iwlCmdScratch 64 rsc")
R("""    let mutable pg = 0
    while pg < 0x4000 do
        pageMapIdentity4k (phys + pg) |> ignore
        pg <- pg + 4096
    iwlBar <- phys""","""    let mutable pg = 0
    while pg < 0x4000 do
        pageMapIdentity4k (int (phys + int64 pg)) |> ignore
        pg <- pg + 4096
    iwlBar <- mmioOf phys""")
R("    putx32 phys\n","    putx32 (int phys)\n")
R("""    iwlSeenTab <- iwlDma 4096
    iwlSeenN <- 0
    if iwlScanStart (wfCapBand2 ||| wfCapBand5 ||| wfCapBand6) 0 0 = 1 then""","""    iwlSeenTab <- iwlDma 4096
    iwlSeenN <- 0
    if iwlScanStart (wfCapBand2 ||| wfCapBand5 ||| wfCapBand6) kptrNull 0 = 1 then""")
R("""    let m = structAt<WfScan> (wfBody h)""","""    let m = kStruct<WfScan> (wfBodyK h)""")
R("        if iwlScanStart bands (wfTailAddr h) m.ssidLen = 0 then","        if iwlScanStart bands (wfTailK h) m.ssidLen = 0 then")
R("    let b = wfBody h\n    if k = wfkScan then","    let b = wfBodyK h\n    if k = wfkScan then")
s=re.sub(r"structAt<(\w+)> b\b", r"kStruct<\1> b", s)
R("""        let a = wfTailAddr h
        if t.protect = 1 && iwlPtk = 1 then ptrWrite8 (a + 1) (rd8 (a + 1) ||| 0x40)
        // the buf stays with the TX slot until the TX response
        if len < 24 || iwlTxQueue a 0 (a + 24) (len - 24) h cookie (iwlMgmtRate ()) = 0 then""","""        let a = wfTailK h
        if t.protect = 1 && iwlPtk = 1 then kWr8 a 1 (kRd8 a 1 ||| 0x40)
        // the buf stays with the TX slot until the TX response
        if len < 24 || iwlTxQueue a 0 (kAdd a 24) (len - 24) h cookie (iwlMgmtRate ()) = 0 then""")
R("""        let a = wfTailAddr h
        if len < 14 || iwlLinkUp = 0""","""        let a = wfTailK h
        if len < 14 || iwlLinkUp = 0""")
R("iwlSecKey m.cipher m.keyIdx m.flags (wfTailAddr h) m.keyLen (int m.rsc)","iwlSecKey m.cipher m.keyIdx m.flags (wfTailK h) m.keyLen m.rsc")
R("""    let f = ndFrame h
    let len = bufLen h""","""    let f = wfNdFrameK h
    let len = bufLen h""")
R("        let et = rd16be (f + 12)","        let et = kRd16be f 12")
R("    Choose(Wrap(WaitFlag iwlFlag, fun _ -> 2),","    Choose(Wrap(WaitFlag (wfKInt iwlFlag), fun _ -> 2),")
open('iwl.fs','w').write(s)
