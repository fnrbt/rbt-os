#!/usr/bin/env bash
# Check the typed page allocator against a synthetic native boot map under
# .NET's int32 semantics, then compile and link the real layer with pinned RBTC.
set -eu -o pipefail
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
B="$R/tools/build/b"
mkdir -p "$R/.cache"
W=$(mktemp -d "$R/.cache/pageint32.XXXXXX")
trap 'rm -rf "$W"' EXIT

# Compile the prerequisite layers in their canonical order.
mapfile -t layers < <(awk '$1 !~ /^#/ && NF { print $1 } $1 == "os/rt_boot.fs" { exit }' "$R/os/files.txt")
layers+=(os/page.fs)

# The real layers run over a 64 MiB host buffer, not physical memory.
cat > "$W/hostprelude.fs" <<'EOF'
[<AutoOpen>]
module HostPrelude
// rbt_prelude.fs signatures for the intrinsics addr.fs and page.fs use, over a
// fake physical memory [0, 64 MiB); any other address throws.
let hostMem : byte[] = Array.zeroCreate (64 * 1024 * 1024)
let hostAt (addr: int64) (n: int) : int =
    if addr < 0L || addr + int64 n > int64 hostMem.Length then failwithf "host: bad address 0x%x" addr
    int addr
let ptrRead8 (addr: int64) : int = int hostMem.[hostAt addr 1]
let ptrRead16 (addr: int64) : int = int (System.BitConverter.ToUInt16(hostMem, hostAt addr 2))
let ptrRead32 (addr: int64) : int = System.BitConverter.ToInt32(hostMem, hostAt addr 4)
let ptrRead64 (addr: int64) : int64 = System.BitConverter.ToInt64(hostMem, hostAt addr 8)
let hostPut (addr: int64) (bytes: byte[]) = Array.blit bytes 0 hostMem (hostAt addr bytes.Length) bytes.Length
let ptrWrite8 (addr: int64) (value: int) : unit = hostMem.[hostAt addr 1] <- byte value
let ptrWrite16 (addr: int64) (value: int) : unit = hostPut addr (System.BitConverter.GetBytes(uint16 value))
let ptrWrite32 (addr: int64) (value: int) : unit = hostPut addr (System.BitConverter.GetBytes value)
let ptrWrite64 (addr: int64) (value: int64) : unit = hostPut addr (System.BitConverter.GetBytes value)
// Unused intrinsics still come from the real prelude.
let memCopyWords (dst: int64) (src: int64) (nWords: int) : unit =
    for w in 0 .. nWords - 1 do ptrWrite64 (dst + int64 w * 8L) (ptrRead64 (src + int64 w * 8L))
let memFill32 (dst: int64) (value: int) (count: int) =
    for i in 0 .. count - 1 do ptrWrite32 (dst + 4L * int64 i) value
let cpuOr64 (dst: int64) (mask: int64) = ptrWrite64 dst (ptrRead64 dst ||| mask)
let cpuXchg64 (addr: int64) (value: int64) : int64 =
    let old = ptrRead64 addr
    ptrWrite64 addr value
    old
let structAt<'T> (addr: int64) : 'T = Unchecked.defaultof<'T>
let objAddr (_x: 'a) : int64 = 0L
let ctxSelfAddr () = 0x2000L
let ctxRead64 (offset: int) = ptrRead64 (ctxSelfAddr () + int64 offset)
let mutable hostRsp = 0L
let cpuReadRsp () : int64 = hostRsp
let mutable hostCr0 = 0x80050033L
let cpuReadCr0 () : int64 = hostCr0
let cpuWriteCr0 (v: int64) : unit = hostCr0 <- v
let cpuReadCr3 () : int64 = 0x5000L
let cpuWriteCr3 (v: int64) : unit = ()
EOF
cat > "$W/run.fs" <<'EOF'
module PageRun
let desc (i: int) (typ: int) (phys: int64) (pages: int64) =
    let d = 0x1000L + int64 (i * 48)
    ptrWrite32 d typ
    ptrWrite64 (d + 8L) phys
    ptrWrite64 (d + 24L) pages
let pinit () =
    // Low RAM, LoaderData, 16-60 MiB, 1 MiB at 2 GiB, guest RAM with
    // a 2 MiB hole at 4 GiB. The last descriptor overlaps the previous one.
    desc 0 7 0x100000L 0x100L
    desc 1 2 0x200000L 0x800L
    desc 2 7 0x1000000L 0x2C00L
    desc 3 7 0x80000000L 0x100L
    desc 4 7 0x100000000L 0x400L
    desc 5 7 0x100600000L 0x400L
    desc 6 7 0x100600000L 0x200L
    ptrWrite64 0x5000L 0x6003L
    ptrWrite64 0x6000L 0x8000000000001183L
    ptrWrite64 0x6020L 0x100000083L
    // Populate the native runtime's ctx-120 boot-info pointer and descriptors.
    ptrWrite64 (ctxSelfAddr () - 120L) 0x3000L
    let map = 0x3050L
    ptrWrite64 (map + 8L) 7L
    ptrWrite64 (map + 16L) 48L
    if pageUefiTypeAt (paddrOf 0x200000L) <> -1 then failwith "missing map"
    ptrWrite64 map 0x1000L
    ptrWrite64 (map + 16L) 0L
    if pageUefiTypeAt (paddrOf 0x100000L) <> -1 then failwith "zero descriptor stride"
    ptrWrite64 (map + 16L) 48L
    if pageUefiTypeAt (paddrOf 0x200000L) <> 2 then failwith "LoaderData"
    if pageUefiTypeAt (paddrOf 0x100000000L) <> 7 then failwith "high RAM"
    hostRsp <- 0x1400000L   // 20 MiB: reserve window is [0, 52 MiB)
    pageInit ()
EOF
cat > "$W/pagetest.fs" <<'EOF'
module PageTest
open PageRun

let check message ok = if not ok then failwith message
let pool = pinit ()
let initial = pagePoolFreeCount pool
let alloc n = pagePoolAllocK pool (n * 1<pages>) 1<pages>
let release k n = pagePoolFreeK pool k (n * 1<pages>)
check "low RAM accounting (stack, metadata, high pool)" (initial = 2238)
let wp = pageWpOff ()
check "CR0.WP disabled" (hostCr0 &&& 0x10000L = 0L)
pageWpRestore wp
check "CR0.WP restored" (hostCr0 &&& 0x10000L <> 0L)

let extent = alloc 1982
let separate = alloc 256
check "stack, kernel metadata and high bitmap excluded" (int64 extent = 0x3442000L)
check "separate conventional extent" (int64 separate = 0x80000000L)
check "both extents exhausted" (pagePoolFreeCount pool = 0 && alloc 1 = kptrNull)
for k in [kptrOf 0x100000L; kptrOf 0x200000L; kptrOf 0x3400000L; kptrOf 0x100000000L; kAdd extent 1<bytes>] do
    check "non-owned frame was admitted" (not (release k 1))
check "oversized release altered accounting" (not (release separate 257) && pagePoolFreeCount pool = 0)
let originalPdpte = ptrRead64 0x6000L
let guard = paddrOfKva extent
check "no frames for guard split" (not (pageTryStackGuard pool guard))
let spare = kAdd extent (1981 * 4096<bytes>)
check "guard pressure setup" (release spare 1)
check "1 GiB guard needs two tables" (not (pageTryStackGuard pool guard))
check "failed split mutated page tables or leaked a frame"
    (ptrRead64 0x6000L = originalPdpte && pagePoolFreeCount pool = 1 && alloc 1 = spare)

let at n = kAdd extent (n * 4096<bytes>)
check "left release" (release extent 65)
check "right release" (release (at 66) 64)
check "fragmentation differs from exhaustion" (pagePoolFreeCount pool = 129 && alloc 66 = kptrNull)
check "left run reused" (alloc 65 = extent)
check "separator release" (release (at 65) 1)
check "left run released again" (release extent 65)
check "invalid request changed accounting" (alloc 0 = kptrNull && alloc -1 = kptrNull && pageAllocAlignedP 1 0 = paddrOf 0L && pagePoolFreeCount pool = 130)
check "merged physically contiguous run" (alloc 130 = extent)
check "release one" (release extent 1)
check "mixed live/free range rejected atomically" (not (release extent 2) && pagePoolFreeCount pool = 1)
check "word-boundary neighbours still live" (release (at 1) 1981)
check "duplicate release did not admit new pages" (not (release (at 1) 1981))
check "separate release" (release separate 256 && pagePoolFreeCount pool = initial)

// The last free bit need not be the end of an aligned run. The highest
// aligned candidate straddles a live page; a lower candidate fits exactly.
let whole = alloc 1982
let lower = 0x3600000L
let lowerIdx = int ((lower - int64 whole) / pageSizeL)
let upper = kAdd whole ((lowerIdx + 513) * 4096<bytes>)
check "release aligned lower hole" (release (kptrOf lower) 512)
check "release unaligned upper hole" (release upper 512)
let aligned = pageAllocAlignedP 512 512
check "aligned search skipped a live separator" (int64 aligned = lower)
check "unaligned run still available" (alloc 512 = upper)
check "both runs and separator still owned" (release whole 1982 && pagePoolFreeCount pool = initial)

let guest = [| for _ in 1 .. 4 -> pageAllocGuestRamP () |]
check "only mapped high chunks, excluding the hole and duplicate descriptor"
    (Array.map int64 guest = [|0x100000000L; 0x100200000L; 0x100600000L; 0x100800000L|] && pageGuestHighFree () = 0)
let low = pageAllocGuestRamP ()
check "aligned low guest fallback" (int64 low > 0L && int64 low < 0x100000000L && int64 low % pagePtSpanL = 0L)
check "ordinary pages account for low guest chunks" (pagePoolFreeCount pool = initial - 512)
pageFreeP low
pageFreeGuestRamP (paddrOf (int64 low + 4096L))
pageFreeGuestRamP (paddrOf 0x100400000L)
pageFreeGuestRamP (paddrOf 0x8000000000L)
check "foreign or unaligned release changed a pool" (pagePoolFreeCount pool = initial - 512 && pageGuestHighFree () = 0)
let low2 = pageAllocGuestRamP ()
let low3 = pageAllocGuestRamP ()
check "three aligned low chunks, no fourth" (int64 low2 > 0L && int64 low3 > 0L && pageAllocGuestRamP () = paddrOf 0L)
pageFreeGuestRamP low
check "released older chunk usable after descending search" (pageAllocGuestRamP () = low)
pageFreeGuestRamP low2
pageFreeGuestRamP low3
pageFreeGuestRamP low
pageFreeGuestRamP low
check "duplicate low guest release" (pagePoolFreeCount pool = initial)
let normal = pageAllocAlignedP 512 512
check "ordinary aligned allocation" (int64 normal > 0L && int64 normal % pagePtSpanL = 0L)
pageFreeGuestRamP normal
check "guest release cannot release ordinary allocation" (pagePoolFreeCount pool = initial - 512)
check "ordinary aligned release" (release (kvaOfPaddr normal) 512)
for p in guest do
    pageFreeGuestRamP p
    pageFreeGuestRamP p
check "duplicate high guest release" (pageGuestHighFree () = 4 && pagePoolFreeCount pool = initial)

let stack = alloc 1
let frame = paddrOfKva stack
let p = int64 frame
check "guard allocation after pressure" (stack <> kptrNull && pageTryStackGuard pool frame)
let pd = ptrRead64 0x6000L &&& 0x000FFFFFFFFFF000L
let pt = ptrRead64 (pd + ((p >>> 21) &&& 511L) * 8L) &&& 0x000FFFFFFFFFF000L
let leaf = pt + ((p >>> 12) &&& 511L) * 8L
check "split preserves NX, PAT and global flags in the saved nonpresent leaf"
    (ptrRead64 leaf = (p ||| 0x8000000000000182L) && pagePoolFreeCount pool = initial - 3)
check "identity mapping cannot replace a guard" (pageMapIdentity4kP frame = 0)
pageStackUnguard frame
check "unguard restores original permissions and retains only the two tables"
    (ptrRead64 leaf = (p ||| 0x8000000000000183L) && release stack 1 && pagePoolFreeCount pool = initial - 2)
printfn "PAGE allocator checks passed"
EOF
{
    printf '#load "%s" "%s"\n' "$R/os/rbt_prelude.fs" "$W/hostprelude.fs"
    printf '#load "%s"\n' "${layers[@]/#/$R/}"
    printf '#load "%s" "%s"\n' "$W/run.fs" "$W/pagetest.fs"
} > "$W/run.fsx"
if ! B_SLOT_AUTO_REMOTE=0 "$B" slot --tag page-int32 -- \
    dotnet fsi --quiet --nologo --define:ADDR64 --define:RBT "$W/run.fsx" > "$W/fsi.out" 2>&1; then
    cat "$W/fsi.out"
    exit 1
fi
grep -aqx 'PAGE allocator checks passed' "$W/fsi.out" || { cat "$W/fsi.out"; exit 1; }

cat > "$W/main.fs" <<'EOF'
module PageMain
let main () : int64 =
    pageInit () |> ignore
    let p = pageAllocP ()
    let k = pageAllocK ()
    pageFreeK k
    pageFreeP p
    int64 (pageMapIdentityRangeP p 8192) + logTailStartK logPersistBase 16384 3L 4
EOF
printf '%s\n' "${layers[@]}" "${W#"$R"/}/main.fs" > "$W/files.txt"
efi=$(B_ROOT="$R" B_EFI_COMPILER=rbt "$B" path efi --files-from "$W/files.txt")
[[ -s $efi ]] || { echo "FAIL: no native page allocator image"; exit 1; }
echo "PASS: synthetic boot-map and allocator checks; pinned RBTC builds the native page layer"
