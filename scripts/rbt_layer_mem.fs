module RbtLayerMem

open RbtLayerTest

// Each check seeds the raw scratch region it uses.
let mtPut (k: KPtr) (n: int) (mul: int) (add: int) =
    let mutable i = 0
    while i < n do
        kWr8 k (i * 1<bytes>) ((i * mul + add) &&& 255)
        i <- i + 1
let mtByteSum (k: KPtr) (n: int) =
    let mutable s = 0
    let mutable i = 0
    while i < n do
        s <- s + kRd8 k (i * 1<bytes>) * (i + 1)
        i <- i + 1
    s
// (RC.30) addr.fs kCopy (int<bytes>) is overlap-safe like kCopyL; kIsNull; spin lock word; overlays.
[<Struct; RawOverlay>]
type MtRec = { mutable A: int; mutable B: int }
let mtP1 k =
    mtPut k 16 1 1
    kCopy (kAdd k 4<bytes>) k 8<bytes>
    be64 k 0<bytes>
let mtP2 k =
    mtPut k 16 1 1
    kCopy k (kAdd k 4<bytes>) 8<bytes>
    be64 k 0<bytes>
let mtP3 k = (if kIsNull kptrNull then 10 else 0) + (if kIsNull k then 1 else 0)
let mtP4 k =
    kWr64 k 0<bytes> 0L
    spinLockK k
    let held = int (kRd64 k 0<bytes>)
    spinUnlockK k
    held * 10 + int (kRd64 k 0<bytes>)
let mtP5 k =
    kZeroL k 64L<bytes>
    let mutable r = overlayStride<MtRec> k 8<bytes> 2
    r.B <- 77
    let r2 = overlay<MtRec> (kAdd k 16<bytes>)
    kRd32 k 20<bytes> * 100 + r2.B
let mtA1 k =
    mtPut k 16 1 1
    kCopyL (kAdd k 4<bytes>) k 8L<bytes>
    be64 k 0<bytes>
let mtA2 k =
    mtPut k 16 1 1
    kCopyL (kAdd k 4<bytes>) k 8L<bytes>
    be64 k 8<bytes>
let mtB1 k =
    mtPut k 16 1 1
    kCopyL k (kAdd k 4<bytes>) 8L<bytes>
    be64 k 0<bytes>
let mtB2 k =
    mtPut k 16 1 1
    kCopyL k (kAdd k 4<bytes>) 8L<bytes>
    be64 k 8<bytes>
let mtC k =
    kZeroL k 8800L<bytes>
    mtPut (kAdd k 3<bytes>) 1000 7 5
    kCopyL (kAdd k 2053<bytes>) (kAdd k 3<bytes>) 1000L<bytes>
    (if kEq (kAdd k 2053<bytes>) (kAdd k 3<bytes>) 1000<bytes> then 1 else 0) * 10
    + (if kEq (kAdd k 2053<bytes>) (kAdd k 3<bytes>) 1001<bytes> then 1 else 0)
let mtD k =
    kZeroL k 8800L<bytes>
    mtPut k 1013 1 0
    kCopyL (kAdd k 13<bytes>) k 1000L<bytes>
    crc32 k 1013<bytes>
let mtD2 k =
    kZeroL k 8800L<bytes>
    mtPut k 1013 3 1
    kCopyL k (kAdd k 13<bytes>) 1000L<bytes>
    crc32 k 1013<bytes>
let mtE k =
    let mutable i = 0
    while i < 32 do
        kWr8 k (i * 1<bytes>) 255
        i <- i + 1
    kZeroL (kAdd k 3<bytes>) 21L<bytes>
    let mutable z = 0
    let mutable j = 0
    while j < 32 do
        if kRd8 k (j * 1<bytes>) = 0 then z <- z + 1
        j <- j + 1
    z * 10000 + kRd8 k 2<bytes> * 10 + (if kRd8 k 24<bytes> = 255 then 1 else 0)
let mtF k =
    kZeroL k 64L<bytes>
    kFill32 (kAdd k 4<bytes>) 5 0x01020304
    be32 k 4<bytes> + kRd32 k 20<bytes> + kRd32 k 24<bytes> + kRd32 k 0<bytes>
let mtG k =
    kZeroL k 8800L<bytes>
    mtPut k 128 1 0
    kCopyRows (kAdd k 1024<bytes>) 32<bytes> k 16<bytes> 12<bytes> 3
    crc32 (kAdd k 1024<bytes>) 96<bytes>
let mtG2 k =
    kZeroL k 8800L<bytes>
    mtPut k 256 5 3
    kCopyRows (kAdd k 1024<bytes>) 16<bytes> k 64<bytes> 16<bytes> 4
    crc32 (kAdd k 1024<bytes>) 80<bytes>
let mtH k =
    let start = kAdd k 5<bytes>
    let expected = kAdd k 4096<bytes>
    mtPut start 4000 7 5
    mtPut expected 4000 7 5
    kFlushRange start 4000<bytes>
    kFlushFence ()
    if kEq start expected 4000<bytes> then 1 else 0
let mtI k =
    kWr64 k 0<bytes> 3L
    kWr64 k 8<bytes> -1L
    kWr64 k 16<bytes> 0x7000000000000000L
    kWr64 k 24<bytes> 0x7000000000000000L
    kSum64 k 31<bytes>
let mtJ k =
    mtPut k 64 1 0
    mtPut (kAdd k 100<bytes>) 64 1 0
    let e1 = if kEq k (kAdd k 100<bytes>) 64<bytes> then 1 else 0
    kWr8 k 62<bytes> 9
    let e2 = if kEq k (kAdd k 100<bytes>) 64<bytes> then 1 else 0
    let e3 = if kEq k (kAdd k 100<bytes>) 62<bytes> then 1 else 0
    e1 * 100 + e2 * 10 + e3
let mtK1 k =
    kZeroL k 32L<bytes>
    setBe16 k 0<bytes> 0x1234
    setBe32 k 2<bytes> 0x89ABCDEF
    setBe64 k 6<bytes> 0x0102030405060708L
    mtByteSum k 16
let mtK2 k =
    setBe16 k 0<bytes> 0x1234
    setBe32 k 2<bytes> 0x89ABCDEF
    be16 k 0<bytes> + be32 k 2<bytes>
let mtK3 k =
    setBe64 k 6<bytes> -2L
    setBe32 k 20<bytes> -1
    be64 k 6<bytes> + int64 (be32 k 20<bytes>)
let mtK4 k =
    setBe64 k 6<bytes> 0x0102030405060708L
    be64 k 6<bytes>
let mtL1 k =
    mtPut k 9 1 49
    crc32 k 9<bytes>
let mtL2 k =
    mtPut k 9 1 49
    crc32c k 9<bytes>
let mtL3 k =
    mtPut k 9 1 49
    let inc = crc32Finish (crc32Update (crc32Update crc32Init k 4<bytes>) (kAdd k 4<bytes>) 5<bytes>)
    let incC = crc32Finish (crc32cUpdate (crc32cUpdate crc32Init k 2<bytes>) (kAdd k 2<bytes>) 7<bytes>)
    (if inc = crc32 k 9<bytes> then 10 else 0) + (if incC = crc32c k 9<bytes> then 1 else 0)
let mtM1 k =
    kWr8 k 0<bytes> 0x00
    kWr8 k 1<bytes> 0x01
    kWr8 k 2<bytes> 0xf2
    kWr8 k 3<bytes> 0x03
    kWr8 k 4<bytes> 0xf4
    kWr8 k 5<bytes> 0xf5
    kWr8 k 6<bytes> 0xf6
    kWr8 k 7<bytes> 0xf7
    inetSum k 8<bytes> 0
let mtM2 k =
    kWr8 k 0<bytes> 0x00
    kWr8 k 1<bytes> 0x01
    kWr8 k 2<bytes> 0xf2
    kWr8 k 3<bytes> 0x03
    kWr8 k 4<bytes> 0xf4
    kWr8 k 5<bytes> 0xf5
    kWr8 k 6<bytes> 0xf6
    kWr8 k 7<bytes> 0xf7
    int64 (inetSum k 7<bytes> 0xf7) * 100000L + int64 (inetSum k 3<bytes> 0xFFFF)
let mtN k =
    mtPut k 1000 7 5
    crc32 k 1000<bytes>
let mtN2 k =
    mtPut k 1000 7 5
    crc32c k 1000<bytes>

let private checkBulk k =
    let src = kAdd k 1<bytes>
    let dst = kAdd k 40003<bytes>
    mtPut src 32785 11 7
    kFill32 (kAdd dst -4<bytes>) 8200 0x89abcdef
    kCopyRows dst 16388<bytes> src 16388<bytes> 16388<bytes> 2
    if not (kEq dst src 32776<bytes>) || kRd32 dst 32776<bytes> <> 0x89abcdef then
        kernelPanic "row copy crossed guard or missed chunk"
    kCopyL dst src 32783L<bytes>
    if not (kEq dst src 32783<bytes>) || kRd8 dst 32783<bytes> <> 0x89 then
        kernelPanic "bulk copy tail"
    kZero dst 32783<bytes>
    kFill32 dst 0 1
    kCopy dst src 0<bytes>
    if kRd32 dst -4<bytes> <> 0x89abcdef || kRd64 dst 0<bytes> <> 0L ||
       kRd64 dst 32775<bytes> <> 0L || kRd8 dst 32783<bytes> <> 0x89 then
        kernelPanic "bulk zero or guard"
    let pixels = Array.init 8196 (fun i -> uint32 i ||| 0x81000000u)
    kCopyPixels dst pixels 2 8194
    if kRd32 dst 0<bytes> <> 0x81000002 || kRd32 dst 32772<bytes> <> 0x81002003 ||
       kRd32 dst 32776<bytes> <> 0 || kRd32 dst -4<bytes> <> 0x89abcdef then kernelPanic "packed pixels"
    let bytes = Array.init 32786 (fun i -> byte (i &&& 255))
    kCopyArrayBytes dst bytes 3 32783
    kCopyArrayBytes dst bytes bytes.Length 0
    for i = 0 to 32782 do
        if kRd8 dst (i * 1<bytes>) <> ((i + 3) &&& 255) then kernelPanic "packed byte slice"
    if kRd8 dst 32783<bytes> <> 0x89 then kernelPanic "packed byte guard"
    kCopy (kAdd src 3<bytes>) src 32780<bytes>
    kCopy src (kAdd src 3<bytes>) 32780<bytes>
    for i = 0 to 32779 do
        if kRd8 src (i * 1<bytes>) <> ((i * 11 + 7) &&& 255) then kernelPanic "overlap"

let check () =
    let k = layerScratch 73728<bytes>
    checkBulk k
    testInt64 "A1" (mtA1 k)
    testInt64 "A2" (mtA2 k)
    testInt64 "B1" (mtB1 k)
    testInt64 "B2" (mtB2 k)
    testInt "C" (mtC k)
    testInt "D" (mtD k)
    testInt "D2" (mtD2 k)
    testInt "E" (mtE k)
    testInt "F" (mtF k)
    testInt "G" (mtG k)
    testInt "G2" (mtG2 k)
    testInt "H" (mtH k)
    testInt64 "I" (mtI k)
    testInt "J" (mtJ k)
    testInt "K1" (mtK1 k)
    testInt "K2" (mtK2 k)
    testInt64 "K3" (mtK3 k)
    testInt64 "K4" (mtK4 k)
    testInt "L1" (mtL1 k)
    testInt "L2" (mtL2 k)
    testInt "L3" (mtL3 k)
    testInt "M1" (mtM1 k)
    testInt64 "M2" (mtM2 k)
    testInt "N" (mtN k)
    testInt "N2" (mtN2 k)
    testInt64 "P1" (mtP1 k)
    testInt64 "P2" (mtP2 k)
    testInt "P3" (mtP3 k)
    testInt "P4" (mtP4 k)
    testInt "P5" (mtP5 k)

let main () = runLayerTest check
