#!/usr/bin/env bash
# Claimed test (track RC, RC.19): os/dev.fs (layer v1) compiles and behaves under fsc's JIT: DMA buffers (opaque
# DmaBuf: zeroed pages, table slots, reuse after free, try-failure), offsets, address arrays and ring slots/publish.
# Page allocator calls are stubbed over a heap array (page.fs needs ring 0); BAR/MSI-X code is type-checked only.
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" devtest.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
qualify() { sed -E 's/(^|[^.A-Za-z0-9_])(rd8|rd16|rd32|rd64|wr8|wr16|wr32|wr64|in8|in16|in32|out8|out16|out32|sfence|mfence|pause|cli|hlt|rdtsc|structAt|physToKva)([ <])/\1Raw.\2\3/g'; }
{ sed '1,2d' "$R/os/units.fs"
  echo "module Raw ="; sed '1d' "$R/os/raw.fs" | sed 's/^/    /'
  sed '1,2d' "$R/os/addr.fs"
  sed '1,2d' "$R/os/time.fs" | grep -v '^open Raw$' | qualify
  sed '1,2d' "$R/os/hw.fs" | grep -v '^open Raw$' | qualify
  cat <<'FSX'
// page.fs stand-ins (ring 0 only on the target): pages carved from a heap array, never reused
let mutable devTestFail = false
let pageAllocContiguousP (count: int) : PAddr =
    if devTestFail then paddrOf 0L
    else
        paddrOf (int64 (kScratch (count * 4096<bytes>)))
let pageAllocContiguousK (count: int) : KPtr = kvaOfPaddr (pageAllocContiguousP count)
let mutable devTestFreed = 0
let pageFreeP (p: PAddr) = devTestFreed <- devTestFreed + 1
let pageMapIdentityRangeP (p: PAddr) (bytes: int) : int = 0
let pageMapIdentityRangeWbP (p: PAddr) (bytes: int) : int = 0
let pageUnmapRangeP (p: PAddr) (bytes: int) = ()
let pageAnyMappedP (p: PAddr) (bytes: int) : int = 0
FSX
  sed '1,2d' "$R/os/dev.fs" | grep -v '^open Raw$' | qualify
  cat <<'FSX'
let d1 = dmaPages 2<pages>
let k1 = dmaBufK d1
kWr32 k1 8188<bytes> 77
printfn "A %d" (int d1)
printfn "B %d" (int (int64 (dmaBufBytes d1)))
printfn "C %d" (if int64 (dmaBufDma d1) = int64 k1 then 1 else 0)
printfn "D %d" (int (int64 (dmaBufAt d1 100L<bytes>) - int64 (dmaBufDma d1)))
let d2 = dmaPages 1<pages>
printfn "E %d" (int d2 * 10 + kRd32 (dmaBufK d2) 0<bytes>)
dmaWrAddrAt d2 3 (dmaOfDevice 0x1_2345_0000L)
printfn "F %d" (int (kRd64 (dmaBufK d2) 24<bytes> >>> 16))
let rk = ringSlotK d2 16<bytes> 5
printfn "G %d" (int (kDiff rk (dmaBufK d2)))
ringPublish32 d2 16<bytes> 5 12<bytes> 0x81
printfn "H %d" (kRd32 rk 12<bytes>)
printfn "I %d" (int (int64 (ringSlotDma d2 16<bytes> 2) - int64 (dmaBufDma d2)))
dmaFree d1
let d3 = dmaPages 1<pages>
printfn "J %d" (int d3 * 10 + devTestFreed)
devTestFail <- true
printfn "K %d" (if dmaBufValid (dmaPagesTry 1<pages>) then 1 else 0)
let devTypeCheckOnly (b: Bdf) =
    let r = pciBarOf b 2
    let m = barMap r
    let k = barMapMem r
    let kept = barWithMappingMem r (fun k2 -> kRd32 k2 0<bytes>)
    barUnmap r
    if barIsIo r then ioWr8 (barPort r) 0<regoff> 1
    msixOn b |> ignore
    msixSetVector b 0 (0x40 * 1<vector>) 0
    int (int64 (barBytes r)) + msixCount b + regRd32 m 0<regoff> + kRd32 k 0<bytes> + (if barPrefetch r then 1 else 0) + int (int64 (barPhys r)) + kept
printfn "L 1"
FSX
} > "$W/dev_test.fsx"
(cd "$W" && TMPDIR="$W" timeout 600 "$FSC" "$W/dev_test.fsx") > "$W/out.txt" 2>&1
rc=$?
got=$(grep -aE '^[A-L] -?[0-9]+$' "$W/out.txt" | tr '\n' ' ')
want="A 1 B 8192 C 1 D 100 E 20 F 74565 G 80 H 129 I 32 J 11 K 0 L 1 "
echo "got:  $got"; echo "want: $want"
if [[ $rc -eq 0 && "$got" == "$want" ]]; then echo "DEV PASS"; exit 0; fi
grep -avE '^\s*\[[0-9]+\] ' "$W/out.txt" | tail -15
echo "DEV FAIL (fsc rc=$rc)"; exit 1
