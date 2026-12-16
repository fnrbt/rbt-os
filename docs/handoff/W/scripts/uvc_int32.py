import sys
f = sys.argv[1]
s = open(f).read()
def R(old, new, cnt=1):
    global s
    n = s.count(old)
    if n != cnt:
        sys.exit("count %d != %d for: %r" % (n, cnt, old[:80]))
    s = s.replace(old, new)

R("""// "[UVC] TEST PASS" / "[UVC] TEST FAIL".
// ============================================================================
""", """// "[UVC] TEST PASS" / "[UVC] TEST FAIL".
//
// int32 port (os/addr.fs): `int` is 32-bit; buf handles are BufH, buf bytes
// are reached as KPtr (bufAddrK/bufAtK + kRd*/kWr*), TSC values and the
// 64-bit USB setup packet are int64. Ring handles and msgs stay int until
// M6 (RingH/MsgH).
// ============================================================================
""")
R("let mutable uvcCfg = 0\n", "let mutable uvcCfg : BufH = bufH 0\n")
R("let mutable uvcIo = 0             // 4 KiB buf for control data\n",
  "let mutable uvcIo : BufH = bufH 0 // 4 KiB buf for control data\n")
R("""let uvcLe16 (a: int) = ptrRead8 a ||| (ptrRead8 (a + 1) <<< 8)
let uvcLe32 (a: int) = uvcLe16 a ||| (uvcLe16 (a + 2) <<< 16)
""", """let uvcLe16 (a: KPtr) (off: int) = kRd8 a off ||| (kRd8 a (off + 1) <<< 8)
let uvcLe32 (a: KPtr) (off: int) = uvcLe16 a off ||| (uvcLe16 a (off + 2) <<< 16)

let uvcBufAlloc (n: int) : BufH = bufH (bufAlloc n)
let uvcBufFree (h: BufH) = if bufRaw h <> 0 then bufRelease (bufRaw h)
""")
# requests: a16 carries the 64-bit setup packet for CTRL
R("let uvcNewReq (op: int) (dci: int) (a16: int) (a24: int) (buf: int) (off: int) (a64: int) =",
  "let uvcNewReq (op: int) (dci: int) (a16: int64) (a24: int) (buf: BufH) (off: int) (a64: int) =")
R("""        ptrWrite64 (p + 16) a16
        ptrWrite64 (p + 24) a24
        ptrWrite64 (p + 32) buf
""", """        kWr64 (kptrOf (int64 p)) 16 a16
        ptrWrite64 (p + 24) a24
        ptrWrite64 (p + 32) (bufRaw buf)
""")
R("""    let setup = (bm &&& 0xFF) ||| ((rq &&& 0xFF) <<< 8) ||| ((wv &&& 0xFFFF) <<< 16) ||| ((wi &&& 0xFFFF) <<< 32)
    uvcCall (uvcNewReq UVC_OP_CTRL 0 setup wl uvcIo 0 0)""",
"""    let setup = int64 (bm &&& 0xFF) ||| (int64 (rq &&& 0xFF) <<< 8) ||| (int64 (wv &&& 0xFFFF) <<< 16) ||| (int64 (wi &&& 0xFFFF) <<< 32)
    uvcCall (uvcNewReq UVC_OP_CTRL 0 setup wl uvcIo 0 0)""")
# descriptor parsing
R("""let uvcParseIf (a: int) =
    uvcPIf <- ptrRead8 (a + 2)
    uvcPAlt <- ptrRead8 (a + 3)
    uvcPCls <- ptrRead8 (a + 5)
    uvcPSub <- ptrRead8 (a + 6)""", """let uvcParseIf (a: KPtr) =
    uvcPIf <- kRd8 a 2
    uvcPAlt <- kRd8 a 3
    uvcPCls <- kRd8 a 5
    uvcPSub <- kRd8 a 6""")
R("""let uvcParseVs (a: int) (v: int) =
    let st = ptrRead8 (a + 2)
    if st = 0x01 then uvcVsEp.[v] <- ptrRead8 (a + 6)""", """let uvcParseVs (a: KPtr) (v: int) =
    let st = kRd8 a 2
    if st = 0x01 then uvcVsEp.[v] <- kRd8 a 6""")
R("""            uvcVsFmt.[v] <- ptrRead8 (a + 3)
            uvcVsFourcc.[v] <- uvcLe32 (a + 5)
            uvcVsBpp.[v] <- ptrRead8 (a + 21)""", """            uvcVsFmt.[v] <- kRd8 a 3
            uvcVsFourcc.[v] <- uvcLe32 a 5
            uvcVsBpp.[v] <- kRd8 a 21""")
R("""        let w = uvcLe16 (a + 5)
        let h = uvcLe16 (a + 7)""", """        let w = uvcLe16 a 5
        let h = uvcLe16 a 7""")
R("""            uvcVsFrame.[v] <- ptrRead8 (a + 3)""", """            uvcVsFrame.[v] <- kRd8 a 3""")
R("""            uvcVsIval.[v] <- uvcLe32 (a + 21)""", """            uvcVsIval.[v] <- uvcLe32 a 21""")
R("""let uvcParseEp (a: int) =""", """let uvcParseEp (a: KPtr) =""")
R("""        let addr = ptrRead8 (a + 2)
        let attr = ptrRead8 (a + 3) &&& 3
        let mp = uvcLe16 (a + 4)""", """        let addr = kRd8 a 2
        let attr = kRd8 a 3 &&& 3
        let mp = uvcLe16 a 4""")
R("""    let b = bufAddr uvcCfg""", """    let b = bufAddrK uvcCfg""")
R("""        let a = b + pos
        let dl = ptrRead8 a
        let dt = ptrRead8 (a + 1)""", """        let a = kAdd b pos
        let dl = kRd8 a 0
        let dt = kRd8 a 1""")
R("""uvcPSub = 1 && ptrRead8 (a + 2) = 1 then
                uvcBcd <- uvcLe16 (a + 3)""", """uvcPSub = 1 && kRd8 a 2 = 1 then
                uvcBcd <- uvcLe16 a 3""")
# frame reassembly
R("let mutable uvcFb = 0           // frame buf being filled",
  "let mutable uvcFb : BufH = bufH 0 // frame buf being filled")
R("    if uvcFb = 0 then uvcFb <- bufAlloc uvcFSize",
  "    if bufRaw uvcFb = 0 then uvcFb <- uvcBufAlloc uvcFSize")
R("    if uvcFill = uvcFSize && uvcFErr = 0 && uvcFb <> 0 then",
  "    if uvcFill = uvcFSize && uvcFErr = 0 && bufRaw uvcFb <> 0 then")
R("""            bufSetLen uvcFb uvcFSize
            ptrWrite64 p uvcFb""", """            bufSetLen (bufRaw uvcFb) uvcFSize
            ptrWrite64 p (bufRaw uvcFb)""")
R("                uvcFb <- 0             // the sink owns that reference now",
  "                uvcFb <- bufH 0        // the sink owns that reference now")
R("""let uvcPayload (buf: int) (off: int) (n: int) =
    let a = bufAt buf off n
    if a <> 0 && n >= 2 then
        uvcPayloads <- uvcPayloads + 1
        let hl = ptrRead8 a
        let fl = ptrRead8 (a + 1)""", """let uvcPayload (buf: BufH) (off: int) (n: int) =
    let a = bufAtK buf off n
    if int64 a <> 0L && n >= 2 then
        uvcPayloads <- uvcPayloads + 1
        let hl = kRd8 a 0
        let fl = kRd8 a 1""")
R("            if dn > 0 && uvcFb <> 0 then", "            if dn > 0 && bufRaw uvcFb <> 0 then")
R("                    let _ = bufCopy uvcFb uvcFill buf (off + hl) dn",
  "                    let _ = bufCopy (bufRaw uvcFb) uvcFill (bufRaw buf) (off + hl) dn")
# streaming
R("let uvcDBuf : int[] = Array.zeroCreate 8", "let uvcDBuf : BufH[] = Array.zeroCreate 8")
R("let uvcRBuf : int[] = Array.zeroCreate 8", "let uvcRBuf : BufH[] = Array.zeroCreate 8")
R("""    let io = bufAddr uvcIo
    memzero io 64
    ptrWrite8 io 1                              // bmHint: dwFrameInterval fixed
    ptrWrite8 (io + 2) uvcVsFmt.[v]
    ptrWrite8 (io + 3) uvcVsFrame.[v]
    ptrWrite32 (io + 4) uvcVsIval.[v]""", """    let io = bufAddrK uvcIo
    let mutable z = 0
    while z < 64 do
        kWr64 io z 0L
        z <- z + 8
    kWr8 io 0 1                                 // bmHint: dwFrameInterval fixed
    kWr8 io 2 uvcVsFmt.[v]
    kWr8 io 3 uvcVsFrame.[v]
    kWr32 io 4 uvcVsIval.[v]""")
R("""    let fmtOk = ptrRead8 (io + 2) = uvcVsFmt.[v] && ptrRead8 (io + 3) = uvcVsFrame.[v]
    let maxPay = uvcLe32 (io + 22)
    let maxFrame = uvcLe32 (io + 18)""", """    let fmtOk = kRd8 io 2 = uvcVsFmt.[v] && kRd8 io 3 = uvcVsFrame.[v]
    let maxPay = uvcLe32 io 22
    let maxFrame = uvcLe32 io 18""")
R("""        let ra = bufAddr uvcRBuf.[k]
        let mutable i = 0
        while i < UVC_TDS do
            let r = ptrRead64 (ra + i * 8)
            let cc = (r >>> 32) &&& 0xFF
            let n = r &&& 0xFFFFF                 // (0xFFFFFFFF would sign-extend in fsc)""",
"""        let ra = bufAddrK uvcRBuf.[k]
        let mutable i = 0
        while i < UVC_TDS do
            let r = kRd64 ra (i * 8)              // actual | cc << 32
            let cc = int ((r >>> 32) &&& 0xFFL)
            let n = int (r &&& 0xFFFFFL)          // (0xFFFFFFFF would sign-extend in fsc)""")
R("        ptrWrite64 (p + 64) uvcRBuf.[k]", "        ptrWrite64 (p + 64) (bufRaw uvcRBuf.[k])")
R("    ptrWrite64 (p + 32) uvcDBuf.[k]", "    ptrWrite64 (p + 32) (bufRaw uvcDBuf.[k])")
R("""    let h = bufAlloc (len * 2)
    uvcDBuf.[k] <- h
    let a = bufAddr h
    let room = 0x10000 - (a &&& 0xFFFF)""", """    let h = uvcBufAlloc (len * 2)
    uvcDBuf.[k] <- h
    let a = bufAddrK h
    let room = 0x10000 - int (int64 a &&& 0xFFFFL)""")
R("            uvcDBuf.[k] <- bufAlloc (UVC_TDS * 4096)", "            uvcDBuf.[k] <- uvcBufAlloc (UVC_TDS * 4096)")
R("        uvcRBuf.[k] <- bufAlloc 4096", "        uvcRBuf.[k] <- uvcBufAlloc 4096")
R("""        if uvcDBuf.[k] <> 0 then bufRelease uvcDBuf.[k]
        if uvcRBuf.[k] <> 0 then bufRelease uvcRBuf.[k]""", """        uvcBufFree uvcDBuf.[k]
        uvcBufFree uvcRBuf.[k]""")
R("""        uvcDBuf.[k] <- 0
        uvcRBuf.[k] <- 0""", """        uvcDBuf.[k] <- bufH 0
        uvcRBuf.[k] <- bufH 0""")
R("""    if uvcFb <> 0 then bufRelease uvcFb
    uvcFb <- 0""", """    uvcBufFree uvcFb
    uvcFb <- bufH 0""")
R("(uvcNewReq UVC_OP_SETIF 0 (uvcVsIf.[v] ||| (uvcAltNum.[ai] <<< 8)) 0 0 0 0)",
  "(uvcNewReq UVC_OP_SETIF 0 (int64 (uvcVsIf.[v] ||| (uvcAltNum.[ai] <<< 8))) 0 (bufH 0) 0 0)")
R("""    let t0 = cpuRdtsc ()""", """    let t0 = int64 (cpuRdtsc ())""")
R("""    let us = if tscPerUs > 0 then (cpuRdtsc () - t0) / tscPerUs else 0""",
  """    let us = if tscPerUs > 0 then int ((int64 (cpuRdtsc ()) - t0) / int64 tscPerUs) else 0""")
R("(uvcNewReq UVC_OP_STOP dci 0 0 0 0 0)", "(uvcNewReq UVC_OP_STOP dci 0L 0 (bufH 0) 0 0)")
R("(uvcNewReq UVC_OP_SETIF 0 uvcVsIf.[v] 0 0 0 0)", "(uvcNewReq UVC_OP_SETIF 0 (int64 uvcVsIf.[v]) 0 (bufH 0) 0 0)")
# attach
R("    uvcCfg <- ptrRead64 (p + 32)", "    uvcCfg <- bufH (ptrRead64 (p + 32))   // our reference")
R("    if uvcIo = 0 then uvcIo <- bufAlloc 4096", "    if bufRaw uvcIo = 0 then uvcIo <- uvcBufAlloc 4096")
R("""    bufRelease uvcCfg
    uvcCfg <- 0""", """    uvcBufFree uvcCfg
    uvcCfg <- bufH 0""")
# sink
R("""let uvcLuma (a: int) (w: int) (fourcc: int) (x: int) (y: int) =
    if fourcc = UVC_YUY2 then ptrRead8 (a + y * w * 2 + x * 2) else ptrRead8 (a + y * w + x)""",
"""let uvcLuma (a: KPtr) (w: int) (fourcc: int) (x: int) (y: int) =
    if fourcc = UVC_YUY2 then kRd8 a (y * w * 2 + x * 2) else kRd8 a (y * w + x)""")
R("let uvcCounter (a: int) (w: int)", "let uvcCounter (a: KPtr) (w: int)")
R("let uvcCompareRow (a: int) (w: int)", "let uvcCompareRow (a: KPtr) (w: int)")
R("        let row = a + y * w * 2\n", "        let row = kAdd a (y * w * 2)\n")
R("""            if ptrRead8 (row + x * 2) <> (p0 &&& 0xFF) then bad <- bad + 1
            if ptrRead8 (row + x * 2 + 1) <> ((p0 >>> 8) &&& 0xFF) then bad <- bad + 1
            if ptrRead8 (row + x * 2 + 2) <> (p1 &&& 0xFF) then bad <- bad + 1
            if ptrRead8 (row + x * 2 + 3) <> ((p0 >>> 16) &&& 0xFF) then bad <- bad + 1""",
"""            if kRd8 row (x * 2) <> (p0 &&& 0xFF) then bad <- bad + 1
            if kRd8 row (x * 2 + 1) <> ((p0 >>> 8) &&& 0xFF) then bad <- bad + 1
            if kRd8 row (x * 2 + 2) <> (p1 &&& 0xFF) then bad <- bad + 1
            if kRd8 row (x * 2 + 3) <> ((p0 >>> 16) &&& 0xFF) then bad <- bad + 1""")
R("        let row = a + y * w\n", "        let row = kAdd a (y * w)\n")
R("            if ptrRead8 (row + x) <> (uvcPat", "            if kRd8 row x <> (uvcPat")
R("let uvcCompare (a: int) (w: int)", "let uvcCompare (a: KPtr) (w: int)")
R("""    let h = ptrRead64 p
    let w = ptrRead64 (p + 8)""", """    let h = bufH (ptrRead64 p)
    let w = ptrRead64 (p + 8)""")
R("""    let a = bufAt h 0 (ptrRead64 (p + 40))
    if a = 0 ||""", """    let a = bufAtK h 0 (ptrRead64 (p + 40))
    if int64 a = 0L ||""")
R("    if h <> 0 then bufRelease h", "    uvcBufFree h")
open(f, "w").write(s)
print("ok")
