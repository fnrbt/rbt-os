#!/usr/bin/env bash
# Claimed test (track RB5, OS layer v1 mem.fs): os/units.fs + os/raw.fs + os/addr.fs + os/mem.fs compile
# and behave under fsc. Builds a .fsx from those files (minus their module headers) plus checks of every
# mem.fs function (overlapping copies both ways, zero, fill, strided rows, flush, sums, compares, byte
# order, RFC 1071, CRC32/CRC32C check values and incremental use), runs it with fsc's JIT mode and
# compares the printed values with ones computed independently (Python zlib / RFC vectors).
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" memtest.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
{ sed '1,2d' "$R/os/units.fs"
  echo "module Raw ="; sed '1d' "$R/os/raw.fs" | sed 's/^/    /'
  sed '1,2d' "$R/os/addr.fs"
  sed '1,2d' "$R/os/mem.fs"; cat <<'FSX'
// ---- mem.fs checks: every function runs on a fresh base address and returns a value; nothing
// allocates between a write and its reads (an fsc collection could move the buffer).
let memTestBase = kScratch 8800<bytes>
let mtBase () = memTestBase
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
let mtP1 () =
    let k = mtBase ()
    mtPut k 16 1 1
    kCopy (kAdd k 4<bytes>) k 8<bytes>
    be64 k 0<bytes>
let mtP2 () =
    let k = mtBase ()
    mtPut k 16 1 1
    kCopy k (kAdd k 4<bytes>) 8<bytes>
    be64 k 0<bytes>
let mtP3 () = (if kIsNull kptrNull then 10 else 0) + (if kIsNull (mtBase ()) then 1 else 0)
let mtP4 () =
    let k = mtBase ()
    kWr64 k 0<bytes> 0L
    spinLockK k
    let held = int (kRd64 k 0<bytes>)
    spinUnlockK k
    held * 10 + int (kRd64 k 0<bytes>)
let mtP5 () =
    let k = mtBase ()
    kZeroL k 64L<bytes>
    let mutable r = overlayStride<MtRec> k 8<bytes> 2
    r.B <- 77
    let r2 = overlay<MtRec> (kAdd k 16<bytes>)
    kRd32 k 20<bytes> * 100 + r2.B
let mtA1 () =
    let k = mtBase ()
    mtPut k 16 1 1
    kCopyL (kAdd k 4<bytes>) k 8L<bytes>
    be64 k 0<bytes>
let mtA2 () =
    let k = mtBase ()
    mtPut k 16 1 1
    kCopyL (kAdd k 4<bytes>) k 8L<bytes>
    be64 k 8<bytes>
let mtB1 () =
    let k = mtBase ()
    mtPut k 16 1 1
    kCopyL k (kAdd k 4<bytes>) 8L<bytes>
    be64 k 0<bytes>
let mtB2 () =
    let k = mtBase ()
    mtPut k 16 1 1
    kCopyL k (kAdd k 4<bytes>) 8L<bytes>
    be64 k 8<bytes>
let mtC () =
    let k = mtBase ()
    kZeroL k 8800L<bytes>
    mtPut (kAdd k 3<bytes>) 1000 7 5
    kCopyL (kAdd k 2053<bytes>) (kAdd k 3<bytes>) 1000L<bytes>
    (if kEq (kAdd k 2053<bytes>) (kAdd k 3<bytes>) 1000<bytes> then 1 else 0) * 10
    + (if kEq (kAdd k 2053<bytes>) (kAdd k 3<bytes>) 1001<bytes> then 1 else 0)
let mtD () =
    let k = mtBase ()
    kZeroL k 8800L<bytes>
    mtPut k 1013 1 0
    kCopyL (kAdd k 13<bytes>) k 1000L<bytes>
    crc32 k 1013<bytes>
let mtD2 () =
    let k = mtBase ()
    kZeroL k 8800L<bytes>
    mtPut k 1013 3 1
    kCopyL k (kAdd k 13<bytes>) 1000L<bytes>
    crc32 k 1013<bytes>
let mtE () =
    let k = mtBase ()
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
let mtF () =
    let k = mtBase ()
    kZeroL k 64L<bytes>
    kFill32 (kAdd k 4<bytes>) 5 0x01020304
    be32 k 4<bytes> + kRd32 k 20<bytes> + kRd32 k 24<bytes> + kRd32 k 0<bytes>
let mtG () =
    let k = mtBase ()
    kZeroL k 8800L<bytes>
    mtPut k 128 1 0
    kCopyRows (kAdd k 1024<bytes>) 32<bytes> k 16<bytes> 12<bytes> 3
    crc32 (kAdd k 1024<bytes>) 96<bytes>
let mtG2 () =
    let k = mtBase ()
    kZeroL k 8800L<bytes>
    mtPut k 256 5 3
    kCopyRows (kAdd k 1024<bytes>) 16<bytes> k 64<bytes> 16<bytes> 4
    crc32 (kAdd k 1024<bytes>) 80<bytes>
let mtH () =
    let k = mtBase ()
    kFlushRange (kAdd k 5<bytes>) 4000<bytes>
    kFlushFence ()
    1
let mtI () =
    let k = mtBase ()
    kWr64 k 0<bytes> 3L
    kWr64 k 8<bytes> -1L
    kWr64 k 16<bytes> 0x7000000000000000L
    kWr64 k 24<bytes> 0x7000000000000000L
    kSum64 k 31<bytes>
let mtJ () =
    let k = mtBase ()
    mtPut k 64 1 0
    mtPut (kAdd k 100<bytes>) 64 1 0
    let e1 = if kEq k (kAdd k 100<bytes>) 64<bytes> then 1 else 0
    kWr8 k 62<bytes> 9
    let e2 = if kEq k (kAdd k 100<bytes>) 64<bytes> then 1 else 0
    let e3 = if kEq k (kAdd k 100<bytes>) 62<bytes> then 1 else 0
    e1 * 100 + e2 * 10 + e3
let mtK1 () =
    let k = mtBase ()
    kZeroL k 32L<bytes>
    setBe16 k 0<bytes> 0x1234
    setBe32 k 2<bytes> 0x89ABCDEF
    setBe64 k 6<bytes> 0x0102030405060708L
    mtByteSum k 16
let mtK2 () =
    let k = mtBase ()
    setBe16 k 0<bytes> 0x1234
    setBe32 k 2<bytes> 0x89ABCDEF
    be16 k 0<bytes> + be32 k 2<bytes>
let mtK3 () =
    let k = mtBase ()
    setBe64 k 6<bytes> -2L
    setBe32 k 20<bytes> -1
    be64 k 6<bytes> + int64 (be32 k 20<bytes>)
let mtK4 () =
    let k = mtBase ()
    setBe64 k 6<bytes> 0x0102030405060708L
    be64 k 6<bytes>
let mtL1 () =
    let k = mtBase ()
    mtPut k 9 1 49
    crc32 k 9<bytes>
let mtL2 () =
    let k = mtBase ()
    mtPut k 9 1 49
    crc32c k 9<bytes>
let mtL3 () =
    let k = mtBase ()
    mtPut k 9 1 49
    let inc = crc32Finish (crc32Update (crc32Update crc32Init k 4<bytes>) (kAdd k 4<bytes>) 5<bytes>)
    let incC = crc32Finish (crc32cUpdate (crc32cUpdate crc32Init k 2<bytes>) (kAdd k 2<bytes>) 7<bytes>)
    (if inc = crc32 k 9<bytes> then 10 else 0) + (if incC = crc32c k 9<bytes> then 1 else 0)
let mtM1 () =
    let k = mtBase ()
    kWr8 k 0<bytes> 0x00
    kWr8 k 1<bytes> 0x01
    kWr8 k 2<bytes> 0xf2
    kWr8 k 3<bytes> 0x03
    kWr8 k 4<bytes> 0xf4
    kWr8 k 5<bytes> 0xf5
    kWr8 k 6<bytes> 0xf6
    kWr8 k 7<bytes> 0xf7
    inetSum k 8<bytes> 0
let mtM2 () =
    let k = mtBase ()
    kWr8 k 0<bytes> 0x00
    kWr8 k 1<bytes> 0x01
    kWr8 k 2<bytes> 0xf2
    kWr8 k 3<bytes> 0x03
    kWr8 k 4<bytes> 0xf4
    kWr8 k 5<bytes> 0xf5
    kWr8 k 6<bytes> 0xf6
    kWr8 k 7<bytes> 0xf7
    int64 (inetSum k 7<bytes> 0xf7) * 100000L + int64 (inetSum k 3<bytes> 0xFFFF)
let mtN () =
    let k = mtBase ()
    mtPut k 1000 7 5
    crc32 k 1000<bytes>
let mtN2 () =
    let k = mtBase ()
    mtPut k 1000 7 5
    crc32c k 1000<bytes>
printfn "A1 %d" (mtA1 ())
printfn "A2 %d" (mtA2 ())
printfn "B1 %d" (mtB1 ())
printfn "B2 %d" (mtB2 ())
printfn "C %d" (mtC ())
printfn "D %d" (mtD ())
printfn "D2 %d" (mtD2 ())
printfn "E %d" (mtE ())
printfn "F %d" (mtF ())
printfn "G %d" (mtG ())
printfn "G2 %d" (mtG2 ())
printfn "H %d" (mtH ())
printfn "I %d" (mtI ())
printfn "J %d" (mtJ ())
printfn "K1 %d" (mtK1 ())
printfn "K2 %d" (mtK2 ())
printfn "K3 %d" (mtK3 ())
printfn "K4 %d" (mtK4 ())
printfn "L1 %d" (mtL1 ())
printfn "L2 %d" (mtL2 ())
printfn "L3 %d" (mtL3 ())
printfn "M1 %d" (mtM1 ())
printfn "M2 %d" (mtM2 ())
printfn "N %d" (mtN ())
printfn "N2 %d" (mtN2 ())
printfn "P1 %d" (mtP1 ())
printfn "P2 %d" (mtP2 ())
printfn "P3 %d" (mtP3 ())
printfn "P4 %d" (mtP4 ())
printfn "P5 %d" (mtP5 ())
FSX
} > "$W/mem_test.fsx"
(cd "$W" && TMPDIR="$W" timeout 600 "$FSC" "$W/mem_test.fsx") > "$W/out.txt" 2>&1
rc=$?
got=$(grep -aE '^[A-Z][0-9]? -?[0-9]+$' "$W/out.txt" | tr '\n' ' ')
want="A1 72623859723010820 A2 361984551210061584 B1 361984551142689548 B2 651345242494996240 C 11 D -1204329076 D2 -1117414443 E 212551 F 84215045 G 243509853 G2 -1914996302 H 1 I 8070450532247928834 J 101 K1 4096 K2 -1985224669 K3 -3 K4 72623859790382856 L1 -873187034 L2 -486108541 L3 11 M1 56818 M2 5681861953 N -911595160 N2 -2034177482 P1 72623859723010820 P2 361984551142689548 P3 10 P4 10 P5 7777 "
echo "got:  $got"
echo "want: $want"
if [[ $rc -eq 0 && "$got" == "$want" ]]; then echo "MEM PASS"; exit 0; fi
grep -avE '^\s*\[[0-9]+\] ' "$W/out.txt" | tail -15
echo "MEM FAIL (fsc rc=$rc)"; exit 1
