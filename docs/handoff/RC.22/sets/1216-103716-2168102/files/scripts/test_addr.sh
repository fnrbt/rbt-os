#!/usr/bin/env bash
# Claimed test (track RC, sets R0-addr, RC.2, RC.4, RC.13): os/units.fs + os/raw.fs + os/addr.fs compile and
# behave under fsc. Builds a .fsx from os/addr.fs (minus its module header) plus
# checks of every helper family (KPtr raw memory, PAddr<->KPtr, MMIO, struct
# overlay via kStruct, handles, offsets), runs it with fsc's JIT mode and
# compares the printed values.
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" addrtest.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
{ sed '1,2d' "$R/os/units.fs"
  echo "module Raw ="; sed '1d' "$R/os/raw.fs" | sed 's/^/    /'
  sed '1,2d' "$R/os/addr.fs"; cat <<'FSX'

[<Struct; RawOverlay>]
type AddrTestDesc = { mutable Addr: int64; mutable Len: int; mutable Flags: int16; mutable Status: byte }

let addrTestBuf = (0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0)
let k0 = kptrOf (int64 (objAddr addrTestBuf + 8))
kWr64 k0 0<bytes> 0x1_2340_0000L
kWr32 k0 8<bytes> 1500
kWr16 k0 12<bytes> 0x8001
kWr8 k0 14<bytes> 3
printfn "A %d" (if kvaOfPaddr (paddrOfKva k0) = k0 then 1 else 0)
printfn "B %d" (int ((kRd64 k0 0<bytes>) >>> 20))
printfn "C %d" (kRd32 k0 8<bytes>)
printfn "D %d" (kRd16 k0 12<bytes>)
printfn "E %d" (mmioRd8 (mmioOf (int64 k0)) 14)
let mutable addrTestD = kStruct<AddrTestDesc> k0
printfn "F %d" (int (addrTestD.Addr >>> 20))
printfn "G %d" addrTestD.Len
addrTestD.Len <- 1600
printfn "H %d" (kRd32 k0 8<bytes>)
printfn "I %d" (bufRaw (bufH 0x1005))
printfn "J %d" (int (kDiff (kAdd k0 40<bytes>) k0))
kWrPtr k0 16<bytes> (kAddL k0 24L<bytes>)
printfn "K %d" (int (kDiff (kRdPtr k0 16<bytes>) k0))
printfn "L %d" (int (dmaRaw (dmaOfKva k0) - int64 k0))
kWr64 k0 32<bytes> 5L
let addrTestOld = kXchg64 k0 32<bytes> 9L
printfn "M %d" (int (addrTestOld * 10L + kRd64 k0 32<bytes>))
printfn "N %d" (dmaLo32 (dmaOfKva (kptrOf 0x1_2345_6789L)))
printfn "O %d" (dmaHi32 (dmaOfKva (kptrOf 0x1_2345_6789L)))
kWr64 k0 40<bytes> 0x0102030405060708L
kWr8 k0 48<bytes> 0x55
kWr8 k0 65<bytes> 7
kWr32 k0 200<bytes> -1
kCopy (kAdd k0 56<bytes>) (kAdd k0 40<bytes>) 9<bytes>
printfn "P %d" (kRd8 k0 64<bytes> * 1000 + int (kRd64 k0 56<bytes> >>> 56))
kZero (kAdd k0 56<bytes>) 9<bytes>
printfn "Q %d" (int (kRd64 k0 56<bytes>) + kRd8 k0 64<bytes>)
printfn "R %d" (kRd8 k0 65<bytes>)
printfn "S %d" (int (kDiff k0 (kptrOfObj addrTestBuf)))
printfn "T %d" (kRaw (kAdd k0 8<bytes>) - kRaw k0)
printfn "U %d" (int (pagesToBytes 3<pages>) + int (bytesToPagesCeil 4097L<bytes>))
printfn "V %d" (sx32 4294967295L + sx32 2147483648L + lsr32 (-1) 28)
printfn "W %d" (if isOnes32 (kRd32 (kptrOf (int64 (Raw.objAddr addrTestBuf) + 8L)) 200<bytes>) then 1 else 0)
printfn "X %d" (seqDiff (seqAdd 2147483647 3) 2147483647 + (if seqLt 2147483647 (seqAdd 2147483647 1) then 100 else 0))
printfn "Y %d" (ip4Octet (ip4Of 192 168 1 77) 0 * 1000 + ip4Octet (ip4Of 192 168 1 77) 3)
printfn "Z %d" (int (msToUs 3L<ms>) + int (sectorsToBytes 2L<sectors>) + int (blkToBytes 2L<blk> 4096<bytes/blk>))
FSX
} > "$W/addr_test.fsx"
(cd "$W" && TMPDIR="$W" timeout 600 "$FSC" "$W/addr_test.fsx") > "$W/out.txt" 2>&1
rc=$?
got=$(grep -aE '^[A-Z] -?[0-9]+$' "$W/out.txt" | tr '\n' ' ')
want="A 1 B 4660 C 1500 D 32769 E 3 F 4660 G 1500 H 1600 I 4101 J 40 K 24 L 0 M 59 N 591751049 O 1 P 85001 Q 0 R 7 S 8 T 8 U 12290 V -2147483634 W 1 X 103 Y 192077 Z 12216 "
echo "got:  $got"
echo "want: $want"
if [[ $rc -eq 0 && "$got" == "$want" ]]; then echo "ADDR PASS"; exit 0; fi
grep -avE '^\s*\[[0-9]+\] ' "$W/out.txt" | tail -15
echo "ADDR FAIL (fsc rc=$rc)"; exit 1
