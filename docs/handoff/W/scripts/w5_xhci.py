import sys
f = sys.argv[1]
s = open(f).read()
def R(old, new, cnt=1):
    global s
    n = s.count(old)
    if n != cnt: sys.exit("count %d != %d for: %r" % (n, cnt, old[:90]))
    s = s.replace(old, new)

# --- (2) interface matching by class / subclass / protocol ---
R("""let usbClassRing : int[] = Array.zeroCreate 256   // interface class -> client ring
""", """// Class clients: (class, subclass, protocol) -> ring; -1 = any (usbClassRegisterIf)
let usbClsMCls : int[] = Array.zeroCreate 16
let usbClsMSub : int[] = Array.zeroCreate 16
let usbClsMProto : int[] = Array.zeroCreate 16
let usbClsMRing : int[] = Array.zeroCreate 16
let mutable usbClsMN = 0
let usbClsRing : int[] = Array.zeroCreate 128     // per slot: client ring (0 = not a class device)
let usbClsIf : int[] = Array.zeroCreate 128       // per slot: interface number that matched
""")
R("""let usbClsCls : int[] = Array.zeroCreate 128      // per slot: claimed interface class
""", """let usbClsCls : int[] = Array.zeroCreate 128      // per slot: cls | sub<<8 | proto<<16 that matched
""")
R("""let usbClassRegister (cls: int) (ring: int) =
    if cls > 0 && cls < 256 then usbClassRing.[cls] <- ring
""", """// Claim devices whose interface matches (cls, sub, proto); sub/proto -1 = any.
// The most specific registration wins (exact > subclass only > class only);
// a device goes whole to the client of its first matching interface.
let usbClassRegisterIf (cls: int) (sub: int) (proto: int) (ring: int) =
    if cls > 0 && cls < 256 && ring <> 0 && usbClsMN < 16 then
        let i = usbClsMN
        usbClsMCls.[i] <- cls
        usbClsMSub.[i] <- sub
        usbClsMProto.[i] <- proto
        usbClsMRing.[i] <- ring
        usbClsMN <- i + 1

let usbClassRegister (cls: int) (ring: int) = usbClassRegisterIf cls (-1) (-1) ring

let usbClsMatchScore (i: int) (cls: int) (sub: int) (proto: int) =
    let okC = usbClsMCls.[i] = cls
    let okS = usbClsMSub.[i] < 0 || usbClsMSub.[i] = sub
    let okP = usbClsMProto.[i] < 0 || usbClsMProto.[i] = proto
    if okC && okS && okP then
        (if usbClsMSub.[i] >= 0 then 2 else 0) + (if usbClsMProto.[i] >= 0 then 1 else 0)
    else -1

// Client ring for an interface (0 = none)
let usbClsMatch (cls: int) (sub: int) (proto: int) =
    let mutable best = 0
    let mutable bestScore = -1
    let mutable i = 0
    while i < usbClsMN do
        let sc = usbClsMatchScore i cls sub proto
        if sc > bestScore then
            best <- usbClsMRing.[i]
            bestScore <- sc
        i <- i + 1
    best
""")
R("""            if clsHit = 0 && usbClassRing.[ifClass &&& 0xFF] <> 0 then clsHit <- ifClass
""", """            if clsHit = 0 then
                let cr = usbClsMatch ifClass ifSubClass ifProtocol
                if cr <> 0 then
                    clsHit <- (ifClass &&& 0xFF) ||| ((ifSubClass &&& 0xFF) <<< 8) ||| ((ifProtocol &&& 0xFF) <<< 16)
                    usbClsRing.[slot] <- cr
                    usbClsIf.[slot] <- ifNum
""")
R("""    let cr = usbClassRing.[usbClsCls.[slot] &&& 0xFF]
    let m = if cr <> 0 then msgAlloc 72 else 0""", """    let cr = usbClsRing.[slot]
    let m = if cr <> 0 then msgAlloc 72 else 0""")
R("""        ptrWrite64 (p + 48) xhciSlotPort.[slot]
        ptrWrite64 (p + 56) 0
        if ringTryWriteWake cr m = 0 then""", """        ptrWrite64 (p + 48) xhciSlotPort.[slot]
        ptrWrite64 (p + 56) usbClsIf.[slot]
        ptrWrite64 (p + 64) usbClsCls.[slot]
        if ringTryWriteWake cr m = 0 then""")
R("""    let cr = usbClassRing.[usbClsCls.[slot] &&& 0xFF]
    let dm = if cr <> 0 then msgAlloc 72 else 0""", """    let cr = usbClsRing.[slot]
    let dm = if cr <> 0 then msgAlloc 72 else 0""")

# --- per-request TRB count (chained TDs) ---
R("""let usbCeQ : int[] = Array.zeroCreate 512
""", """let usbCeQ : int[] = Array.zeroCreate 512
let usbCeQn : int[] = Array.zeroCreate 512        // TRBs of each queued request
""")
R("""        usbCeQ.[e * 16 + ((usbCeHead.[e] + usbCeCount.[e]) &&& 15)] <- m
""", """        usbCeQ.[e * 16 + ((usbCeHead.[e] + usbCeCount.[e]) &&& 15)] <- m
        usbCeQn.[e * 16 + ((usbCeHead.[e] + usbCeCount.[e]) &&& 15)] <- trbs
""")
R("""            let len = ptrRead64 (p + 16)
            ptrWrite64 (p + 24) (if resid > len then 0 else len - resid)
            usbCeTrbs.[e] <- usbCeTrbs.[e] - 1
""", """            let len = ptrRead64 (p + 16)
            // chained OUT TD: the event is for the TRB with IOC (or the one
            // that failed); a successful TD moved all of its bytes
            let actual = if cc = 1 && ptrRead64 p = 16 then len elif resid > len then 0 else len - resid
            ptrWrite64 (p + 24) actual
            usbCeTrbs.[e] <- usbCeTrbs.[e] - usbCeQn.[e * 16 + usbCeHead.[e]]
""")
# Link TRB inside a chained TD carries the chain bit (xHCI 1.2 4.11.5.1)
R("""        lt.control <- cyc ||| (TRB_LINK <<< 10) ||| (1 <<< 1)
""", """        lt.control <- cyc ||| (TRB_LINK <<< 10) ||| (1 <<< 1) ||| (ctrl &&& 0x10)
""")

# --- (1) BULK_OUT (op 16) ---
R("""// One isoch TD (single TRB) of `len` bytes at `a`; HS: MaxBurst 0, so""",
"""// Bulk OUT (op 16): one TD of up to 256 KiB, split into chained Normal TRBs
// at 64 KiB boundaries; TD Size = packets still to come after each TRB; +64
// bit0 = ZLP (a zero-length TRB ends the TD when len is a multiple of
// wMaxPacketSize). Completion: +48 status, +24 bytes moved.
let USB_BULK_OUT_MAX = 262144

let usbClsOutTrbs (a: int) (len: int) =
    let mutable n = 0
    let mutable pos = 0
    while pos < len do
        let room = 0x10000 - ((a + pos) &&& 0xFFFF)
        pos <- pos + (if room < len - pos then room else len - pos)
        n <- n + 1
    n

let usbClsBulkOutTrbs (slot: int) (dci: int) (a: int) (len: int) (maxp: int) (zlp: int) =
    let mutable pos = 0
    while pos < len do
        let room = 0x10000 - ((a + pos) &&& 0xFFFF)
        let n = if room < len - pos then room else len - pos
        let left = len - pos - n
        let pk = (left + maxp - 1) / maxp
        let tds = if pk > 31 then 31 else pk
        let last = left = 0 && zlp = 0
        let ctl = (TRB_NORMAL <<< 10) ||| (if last then (1 <<< 5) else (1 <<< 4))
        let x = a + pos
        xhciTrPut slot dci (x &&& 0xFFFFFFFF) ((x >>> 32) &&& 0xFFFFFFFF) (n ||| (tds <<< 17)) ctl
        pos <- pos + n
    if zlp = 1 then xhciTrPut slot dci 0 0 0 ((TRB_NORMAL <<< 10) ||| (1 <<< 5))

let usbClsBulkOut (m: int) (slot: int) (dci: int) =
    let p = msgPayload m
    let len = ptrRead64 (p + 16)
    let buf = ptrRead64 (p + 32)
    let off = ptrRead64 (p + 56)
    let a = if bufValid buf = 1 && off >= 0 && len > 0 && len <= USB_BULK_OUT_MAX && off + len <= bufCap buf then bufAddr buf + off else 0
    let mp = usbClsEpMp.[slot * 32 + dci] &&& 0x7FF
    let maxp = if mp > 0 then mp else 512
    let zlp = if (ptrRead64 (p + 64) &&& 1) <> 0 && len % maxp = 0 then 1 else 0
    if a = 0 || dci < 2 || (dci &&& 1) <> 0 || usbClsEpReady slot dci = 0 then usbClsReject m USB_EBADREQ
    elif usbCePush slot dci m (usbClsOutTrbs a len + zlp) < 0 then usbClsReject m USB_EAGAIN
    else
        bufRetain buf
        ptrWrite64 (p + 24) 0
        usbClsBulkOutTrbs slot dci a len maxp zlp
        xhciRingDoorbell slot dci

// One isoch TD (single TRB) of `len` bytes at `a`; HS: MaxBurst 0, so""")
R("""    elif op = 14 then usbClsIso m slot dci
""", """    elif op = 14 then usbClsIso m slot dci
    elif op = 16 then usbClsBulkOut m slot dci
""")
open(f, "w").write(s)
print("ok")
