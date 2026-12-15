[<AutoOpen>]
module AcpiRes

// Resource-template decoder (_CRS/_PRS/_AEI buffers), field-for-field the
// same values ACPICA's resource manager produces (rsconvert tables).
//
// Each descriptor decodes into an ARes: RKind (ACPI_RESOURCE_TYPE_* number),
// RV (scalar fields in a fixed per-kind order, see resFieldNames), RList
// (IRQ / DMA channel / GPIO pin list), and an optional ResourceSource.

type ARes =
    { RKind: int; RV: int64[]; RList: int64[]
      RSrc: ABuf; RSrcIdx: int; RHasSrc: bool }

let rkIrq = 0
let rkDma = 1
let rkStartDep = 2
let rkEndDep = 3
let rkIo = 4
let rkFixedIo = 5
let rkVendor = 6
let rkEnd = 7
let rkMem24 = 8
let rkMem32 = 9
let rkFixMem32 = 10
let rkAddr16 = 11
let rkAddr32 = 12
let rkAddr64 = 13
let rkXAddr64 = 14
let rkXIrq = 15
let rkGenReg = 16
let rkGpio = 17
let rkFixDma = 18
let rkSerial = 19

let resB (b: ABuf) (i: int) : int64 = if i < b.BLen then int64 (abGet b i) else 0L
let resW (b: ABuf) (i: int) : int64 = resB b i ||| (resB b (i + 1) <<< 8)
let resD (b: ABuf) (i: int) : int64 = resW b i ||| (resW b (i + 2) <<< 16)
let resQ (b: ABuf) (i: int) : int64 = resD b i ||| (resD b (i + 4) <<< 32)
let bit (v: int64) (n: int) : int64 = (v >>> n) &&& 1L
let bits2 (v: int64) (n: int) : int64 = (v >>> n) &&& 3L

let noSrc = abNew 0
let mkRes (k: int) (v: int64[]) (l: int64[]) : ARes =
    { RKind = k; RV = v; RList = l; RSrc = noSrc; RSrcIdx = 0; RHasSrc = false }

// string at [s, e) up to NUL
let resString (b: ABuf) (s: int) (e: int) : ABuf =
    let mutable n = 0
    while s + n < e && s + n < b.BLen && abGet b (s + n) <> 0 do n <- n + 1
    let r = abNew n
    let mutable i = 0
    while i < n do
        abSet r i (abGet b (s + i))
        i <- i + 1
    r

// optional ResourceSourceIndex + ResourceSource after a fixed part
let withSrc (r: ARes) (b: ABuf) (at: int) (e: int) : ARes =
    if e > at then
        let s = resString b (at + 1) e
        if e > at + 1 then { r with RSrc = s; RSrcIdx = int (resB b at); RHasSrc = true }
        else r
    else r

let bitList (mask: int64) (nbits: int) : int64[] =
    let mutable cnt = 0
    let mutable i = 0
    while i < nbits do
        if ((mask >>> i) &&& 1L) <> 0L then cnt <- cnt + 1
        i <- i + 1
    let r = Array.create cnt 0L
    let mutable k = 0
    i <- 0
    while i < nbits do
        if ((mask >>> i) &&& 1L) <> 0L then
            r.[k] <- int64 i
            k <- k + 1
        i <- i + 1
    r

// address-space common part: rtype pc dec minf maxf f1 f2 f3 (type specific)
let addrCommon (b: ABuf) : int64[] =
    let rt = resB b 3
    let gf = resB b 4
    let ts = resB b 5
    let f1 = if rt = 0L then bit ts 0 elif rt = 1L then bits2 ts 0 else ts
    let f2 = if rt = 0L then bits2 ts 1 elif rt = 1L then bit ts 4 else 0L
    let f3 = if rt = 0L then bits2 ts 3 elif rt = 1L then bit ts 5 else 0L
    let f4 = if rt = 0L then bit ts 5 else 0L
    [| rt; bit gf 0; bit gf 1; bit gf 2; bit gf 3; f1; f2; f3; f4 |]

let resN (b: ABuf) (w: int) (i: int) : int64 = if w = 2 then resW b i elif w = 4 then resD b i else resQ b i
let addrRes (k: int) (b: ABuf) (w: int) (len: int) : ARes =
    let c = addrCommon b
    let s = 6
    let v = Array.create 14 0L
    let mutable i = 0
    while i < 9 do
        v.[i] <- c.[i]
        i <- i + 1
    v.[9] <- resN b w s
    v.[10] <- resN b w (s + w)
    v.[11] <- resN b w (s + 2 * w)
    v.[12] <- resN b w (s + 3 * w)
    v.[13] <- resN b w (s + 4 * w)
    withSrc (mkRes k v [||]) b (s + 5 * w) (3 + len)

// decode one large descriptor at offset 0 of b (b = just this descriptor)
let decodeLarge (tag: int) (b: ABuf) (len: int) : ARes =
    if tag = 0x81 then mkRes rkMem24 [| bit (resB b 3) 0; resW b 4; resW b 6; resW b 8; resW b 10 |] [||]
    elif tag = 0x85 then mkRes rkMem32 [| bit (resB b 3) 0; resD b 4; resD b 8; resD b 12; resD b 16 |] [||]
    elif tag = 0x86 then mkRes rkFixMem32 [| bit (resB b 3) 0; resD b 4; resD b 8 |] [||]
    elif tag = 0x82 then mkRes rkGenReg [| resB b 3; resB b 4; resB b 5; resB b 6; resQ b 7 |] [||]
    elif tag = 0x84 then mkRes rkVendor [| int64 len |] [||]
    elif tag = 0x88 then addrRes rkAddr16 b 2 len
    elif tag = 0x87 then addrRes rkAddr32 b 4 len
    elif tag = 0x8A then addrRes rkAddr64 b 8 len
    elif tag = 0x8B then
        let c = addrCommon b
        let v = Array.create 15 0L
        let mutable i = 0
        while i < 9 do
            v.[i] <- c.[i]
            i <- i + 1
        v.[9] <- resQ b 8
        v.[10] <- resQ b 16
        v.[11] <- resQ b 24
        v.[12] <- resQ b 32
        v.[13] <- resQ b 40
        v.[14] <- resQ b 48
        mkRes rkXAddr64 v [||]
    elif tag = 0x89 then
        let f = resB b 3
        let cnt = int (resB b 4)
        let irqs = Array.create cnt 0L
        let mutable i = 0
        while i < cnt do
            irqs.[i] <- resD b (5 + 4 * i)
            i <- i + 1
        withSrc (mkRes rkXIrq [| bit f 0; bit f 1; bit f 2; bit f 3; bit f 4 |] irqs) b (5 + 4 * cnt) (3 + len)
    elif tag = 0x8C then
        let gf = resW b 5
        let inf = resW b 7
        let pinOff = int (resW b 14)
        let srcOff = int (resW b 17)
        let venOff = int (resW b 19)
        let venLen = resW b 21
        let npins = (srcOff - pinOff) / 2
        let pins = Array.create (if npins > 0 then npins else 0) 0L
        let mutable i = 0
        while i < npins do
            pins.[i] <- resW b (pinOff + 2 * i)
            i <- i + 1
        let v = [| resB b 3; resB b 4; bit gf 0; resB b 9; bit inf 3; bit inf 4; bits2 inf 0; bit inf 0; bits2 inf 1; resW b 10; resW b 12; venLen |]
        let r = mkRes rkGpio v pins
        if venOff > srcOff then { r with RSrc = resString b srcOff venOff; RSrcIdx = int (resB b 16); RHasSrc = true }
        else r
    elif tag = 0x8E then
        let ty = resB b 5
        let fl = resB b 6
        let tsf = resW b 7
        let tdl = int (resW b 10)
        let minLen = if ty = 1L then 6 elif ty = 2L then 9 elif ty = 3L then 10 else 0
        let common = [| ty; resB b 3; bit fl 1; bit fl 0; bit fl 2; resB b 9; int64 (tdl - minLen) |]
        let spec =
            if ty = 1L then [| bit tsf 0; resW b 16; resD b 12 |]
            elif ty = 2L then [| bit tsf 0; bit tsf 1; resB b 16; resB b 17; resB b 18; resW b 19; resD b 12 |]
            elif ty = 3L then [| bit tsf 7; (tsf >>> 4) &&& 7L; bits2 tsf 2; bits2 tsf 0; resB b 20; resB b 21; resW b 16; resW b 18; resD b 12 |]
            else [||]
        let v = Array.create (common.Length + spec.Length) 0L
        let mutable i = 0
        while i < common.Length do
            v.[i] <- common.[i]
            i <- i + 1
        let mutable j = 0
        while j < spec.Length do
            v.[common.Length + j] <- spec.[j]
            j <- j + 1
        let srcAt = 12 + tdl
        let r = mkRes rkSerial v [||]
        if 3 + len > srcAt then { r with RSrc = resString b srcAt (3 + len); RSrcIdx = int (resB b 4); RHasSrc = true }
        else r
    else mkRes -1 [| int64 tag |] [||]

let decodeSmall (tag: int) (b: ABuf) (len: int) : ARes =
    let ty = (tag >>> 3) &&& 0xF
    if ty = 0x4 then
        let mask = resW b 1
        if len >= 3 then
            let f = resB b 3
            mkRes rkIrq [| int64 len; bit f 0; bit f 3; bit f 4; bit f 5 |] (bitList mask 16)
        else mkRes rkIrq [| int64 len; 1L; 0L; 0L; 0L |] (bitList mask 16)
    elif ty = 0x5 then
        let f = resB b 2
        mkRes rkDma [| bits2 f 5; bit f 2; bits2 f 0 |] (bitList (resB b 1) 8)
    elif ty = 0x6 then
        if len >= 1 then
            let f = resB b 1
            mkRes rkStartDep [| int64 len; bits2 f 0; bits2 f 2 |] [||]
        else mkRes rkStartDep [| 0L; 1L; 1L |] [||]
    elif ty = 0x7 then mkRes rkEndDep [||] [||]
    elif ty = 0x8 then mkRes rkIo [| bit (resB b 1) 0; resW b 2; resW b 4; resB b 6; resB b 7 |] [||]
    elif ty = 0x9 then mkRes rkFixedIo [| resW b 1; resB b 3 |] [||]
    elif ty = 0xA then mkRes rkFixDma [| resW b 1; resW b 3; resB b 5 |] [||]
    elif ty = 0xE then mkRes rkVendor [| int64 len |] [||]
    elif ty = 0xF then mkRes rkEnd [||] [||]
    else mkRes -1 [| int64 tag |] [||]

// length validation like ACPICA AcpiUtValidateResource
let smallLenOk (ty: int) (len: int) : bool =
    if ty = 0x4 then len = 2 || len = 3
    elif ty = 0x5 then len = 2
    elif ty = 0x6 then len = 0 || len = 1
    elif ty = 0x7 then len = 0
    elif ty = 0x8 then len = 7
    elif ty = 0x9 then len = 3
    elif ty = 0xA then len = 5
    elif ty = 0xE then true
    elif ty = 0xF then len = 1
    else false
let largeLenOk (tag: int) (len: int) : bool =
    if tag = 0x81 then len = 9
    elif tag = 0x82 then len = 12
    elif tag = 0x84 then true
    elif tag = 0x85 then len = 17
    elif tag = 0x86 then len = 9
    elif tag = 0x87 then len >= 23
    elif tag = 0x88 then len >= 13
    elif tag = 0x89 then len >= 6
    elif tag = 0x8A then len >= 43
    elif tag = 0x8B then len = 53
    elif tag = 0x8C then len >= 22
    elif tag = 0x8E then len >= 11
    else false

let subBuf (b: ABuf) (s: int) (n: int) : ABuf =
    let r = abNew n
    let mutable i = 0
    while i < n do
        abSet r i (abGet b (s + i))
        i <- i + 1
    r

// decode a whole template; None if ACPICA would reject it
let resDecode (b: ABuf) : ARes[] option =
    let out = Array.create 64 (mkRes -1 [||] [||])
    let mutable acc = out
    let mutable n = 0
    let mutable i = 0
    let mutable bad = false
    let mutable fin = false
    while not bad && not fin do
        if i >= b.BLen then bad <- true
        else
            let h = abGet b i
            let (r, total) =
                if (h &&& 0x80) <> 0 then
                    let len = int (resW b (i + 1))
                    if i + 3 + len > b.BLen || not (largeLenOk h len) then (mkRes -1 [||] [||], -1)
                    else (decodeLarge h (subBuf b i (3 + len)) len, 3 + len)
                else
                    let len = h &&& 7
                    let ty = (h >>> 3) &&& 0xF
                    if i + 1 + len > b.BLen || not (smallLenOk ty len) then (mkRes -1 [||] [||], -1)
                    else (decodeSmall h (subBuf b i (1 + len)) len, 1 + len)
            if total < 0 then bad <- true
            else
                if n >= acc.Length then
                    let g = Array.create (acc.Length * 2) (mkRes -1 [||] [||])
                    let mutable k = 0
                    while k < n do
                        g.[k] <- acc.[k]
                        k <- k + 1
                    acc <- g
                acc.[n] <- r
                n <- n + 1
                i <- i + total
                if r.RKind = rkEnd then fin <- true
    if bad then None
    else
        let res = Array.create n (mkRes -1 [||] [||])
        let mutable k = 0
        while k < n do
            res.[k] <- acc.[k]
            k <- k + 1
        Some res
