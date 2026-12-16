#!/usr/bin/env bash
# Claimed test (RB8, dev.fs vectorAlloc): under fsc's JIT, vectorAlloc hands out 0x50..0xEF in order, skipping
# every lyrVectorReserved vector (the fixed vectors still in drivers), 123 in all, the last 0xEF; no reserved
# vector is ever returned. Same harness as test_dev.sh (page allocator stubbed over a heap array). msiProgram
# is type-checked only.
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" vectest.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
qualify() { sed -E 's/(^|[^.A-Za-z0-9_])(rd8|rd16|rd32|rd64|wr8|wr16|wr32|wr64|in8|in16|in32|out8|out16|out32|sfence|mfence|pause|cli|hlt|rdtsc|structAt|physToKva)([ <])/\1Raw.\2\3/g'; }
{ sed '1,2d' "$R/os/units.fs"
  echo "module Raw ="; sed '1d' "$R/os/raw.fs" | sed 's/^/    /'
  sed '1,2d' "$R/os/addr.fs"
  sed '1,2d' "$R/os/time.fs" | grep -v '^open Raw$' | qualify
  sed '1,2d' "$R/os/hw.fs" | grep -v '^open Raw$' | qualify
  cat <<'FSX'
// page.fs stand-ins (ring 0 only on the target): pages carved from a heap array, never reused
let devTestArena : int64[] = Array.zeroCreate 20000
let mutable devTestNext = ((Raw.objAddr devTestArena + 16L + 4095L) / 4096L) * 4096L
let mutable devTestFail = false
let pageAllocContiguousP (count: int) : PAddr =
    if devTestFail then paddrOf 0L
    else
        let p = devTestNext
        devTestNext <- devTestNext + int64 count * 4096L
        paddrOf p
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
let mutable vtBad = 0
let mutable vtCount = 0
let mutable vtLast = 0
let mutable vtFirst12 = 0L
while vtCount < 123 do
    let v = int (vectorAlloc ())
    if lyrVectorReserved v || v < 0x50 || v > 0xEF || v <= vtLast then vtBad <- vtBad + 1
    if vtCount < 12 then vtFirst12 <- vtFirst12 * 3L + int64 v
    vtLast <- v
    vtCount <- vtCount + 1
printfn "A %d" vtBad
printfn "B %d" vtLast
printfn "C %d" vtFirst12
let mutable vtRes = 0
let mutable vi = 0x50
while vi <= 0xEF do
    if lyrVectorReserved vi then vtRes <- vtRes + 1
    vi <- vi + 1
printfn "D %d" vtRes
printfn "E %d" (if lyrVectorReserved 0x30 && lyrVectorReserved 0x78 && lyrVectorReserved 0xFF && lyrVectorReserved 0 && not (lyrVectorReserved 0x80) then 1 else 0)
let vecTypeCheckOnly (b: Bdf) = msiProgram b (0x50 * 1<vector>) 0
printfn "F 1"
FSX
} > "$W/vec_test.fsx"
(cd "$W" && TMPDIR="$W" timeout 600 "$FSC" "$W/vec_test.fsx") > "$W/out.txt" 2>&1
rc=$?
got=$(grep -aE '^[A-F] -?[0-9]+$' "$W/out.txt" | tr '\n' ' ')
want="A 0 B 239 C 21390632 D 37 E 1 F 1 "
echo "got:  $got"; echo "want: $want"
if [[ $rc -eq 0 && "$got" == "$want" ]]; then echo "VECTOR PASS"; exit 0; fi
grep -avE '^\s*\[[0-9]+\] ' "$W/out.txt" | tail -15
echo "VECTOR FAIL (fsc rc=$rc)"; exit 1
