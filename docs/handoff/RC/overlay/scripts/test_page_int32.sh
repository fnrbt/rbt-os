#!/usr/bin/env bash
# Claimed test (track RB8 = RB7.4): os/page.fs under both integer models.
#  1. fsc JIT (fsc prelude: int is 64-bit): allocator checks (bitmap words,
#     wrap-around, contiguous runs across a 64-page word, free, range limits,
#     typed and int APIs) on a bitmap placed in a test buffer.
#  2. dotnet fsi --define:ADDR64 (standard int32 semantics, the rbt model):
#     a. page.fs type-checks against os/rbt_prelude.fs (the int32 port);
#     b. with a host prelude (same signatures, a fake 64 MiB physical memory)
#        pageInit runs on a synthetic UEFI map (stack window, RAM at 2 GiB and
#        above 4 GiB) and must place the bitmap and count pages as expected;
#        then the checks of 1 run again.
#  3. If $RBTC_LAYER names an rbtc that handles units of measure (rbt fsc-os 99dea2c9+; the
#     pinned $RBTC that b exports does not yet), rbtc compiles page.fs (ADDR64).
#     Otherwise this part prints SKIP.
# base.fs is replaced by a stub of the names page.fs uses (as base.fs types
# them today); the stub goes when base.fs is ported.
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" pageint32.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
fail=0

cat > "$W/basestub.fs" <<'EOF'
[<AutoOpen>]
module BaseStub
let ctxMemoryMapBase = 40
let ctxMemoryMapCount = 48
let ctxMemoryMapDescSize = 56
let mutable pageAllocLock = 0
let spinLock (lockAddr: int) = ()
let spinUnlock (lockAddr: int) = ()
let mutable logRingBase = 0
let mutable logRingSize = 8192
let mutable logRingPos = 0
let mutable logRingPosSlot = 0
let putS (s: string) = ()
let putd (n: int) = ()
let putc (c: int) = ()
let kernelPanic (msg: string) = ()
EOF

# Allocator checks; the caller has pointed pageBitmapBase at 128 KiB of zeroes.
cat > "$W/body.fs" <<'EOF'
let pt () =
    let mutable i = 0
    while i < 200 do
        bitmapSet i
        freePages <- freePages + 1
        i <- i + 1
    nextFreeHint <- 0
    let a = pageAlloc ()
    printfn "A %d" (a / 4096)
    let c = pageAllocContiguous 70
    printfn "B %d" ((c - 0x100000) / 4096)
    printfn "C %d" freePages
    pageFree (c + 63 * 4096)
    let c2 = pageAllocContiguousP 129
    printfn "D %d" (pageIdxOfPaddr c2)
    let d = pageAllocK ()
    printfn "E %d" (pageIdxOfPaddr (paddrOfKva d))
    printfn "F %d" (pageAlloc () + int (int64 (pageAllocContiguousK 2)))
    pt2 ()
EOF
cat > "$W/body2.fs" <<'EOF'
let pt2 () =
    bitmapSet 63
    bitmapSet 127
    printfn "G %d" (bitmapTest 62 * 1000 + bitmapTest 63 * 100 + bitmapTest 64 * 10 + bitmapTest 127)
    bitmapClear 63
    printfn "H %d" (bitmapTest 63 * 10 + bitmapTest 127)
    printfn "I %d" (pageIdxOfPaddr (paddrOf 0xFFFFFL))
    printfn "J %d" (pageIdxOfPaddr (paddrOf 0x100000000L))
    printfn "K %d" (pageIdxOfPaddr (paddrOf 0xFFFFF000L))
    let before = freePages
    pageFreeP (paddrOf 0x100001000L)
    pageFreeK (kptrOf 0x100000L)
    printfn "L %d" (freePages - before)
    printfn "M %d" (int (pageAlignUp 0x1001L + pageAlignDown 0x1FFFL))
    printfn "N %d" (pageIdxClamp 0x200000000000L + pageIdxClamp 0x1000L)
    printfn "O %d" (int (pagePdptSpanL >>> 30))
EOF
want="A 256 B 1 C 129 D 71 E 64 F 0 G 101 H 1 I -1 J -1 K 1048319 L 1 M 12288 N 1048320 O 512 "

check() {  # name file want
  got=$(grep -aE '^[A-Z][A-Z0-9]? -?[0-9]+$' "$2" | tr '\n' ' ')
  if [ "$got" = "$3" ]; then echo "PASS: $1"
  else echo "got:  $got"; echo "want: $3"; tail -20 "$2"; echo "FAIL: $1"; fail=1; fi
}

# 1. fsc JIT (64-bit int model). The bitmap goes in an fsc int[] (8-byte slots,
#    data at +16: fsc's layout, test-only).
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
{ sed '1,2d' "$R/os/units.fs"; echo "module Raw ="; sed '1d' "$R/os/raw.fs" | sed 's/^/    /'
  sed '1,2d' "$R/os/addr.fs"; sed '1,2d' "$W/basestub.fs"; sed '1,2d' "$R/os/page.fs"
  cat "$W/body2.fs" "$W/body.fs"
  echo 'let pageTestBuf : int[] = Array.zeroCreate 16400'
  echo 'pageBitmapBase <- kAdd (kptrOfObj pageTestBuf) 16<bytes>'
  echo 'pt ()'; } > "$W/fsc_test.fsx"
(cd "$W" && TMPDIR="$W" timeout 600 "$FSC" "$W/fsc_test.fsx") > "$W/fsc.out" 2>&1
check "page.fs allocator under fsc (64-bit int)" "$W/fsc.out" "$want"

# 2a. Type check against the rbt prelude (nothing runs: the stubs are no-ops).
cat > "$W/tc.fsx" <<EOF
#load "$R/os/rbt_prelude.fs" "$R/os/units.fs" "$R/os/raw.fs" "$R/os/addr.fs" "$W/basestub.fs" "$R/os/page.fs"
printfn "TC 1"
EOF
(cd "$W" && timeout 600 dotnet fsi --quiet --nologo --define:ADDR64 "$W/tc.fsx") > "$W/tc.out" 2>&1
check "page.fs type-checks as the int32 port (dotnet fsi, ADDR64, rbt_prelude.fs)" "$W/tc.out" "TC 1 "

# 2b. Run under int32 semantics with a host prelude over fake physical memory.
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
// (RB7.4) Every other intrinsic os/raw.fs wraps comes from os/rbt_prelude.fs, loaded first; this module shadows it.
let memCopyWords (dst: int64) (src: int64) (nWords: int) : unit =
    for w in 0 .. nWords - 1 do ptrWrite64 (dst + int64 w * 8L) (ptrRead64 (src + int64 w * 8L))
let cpuXchg64 (addr: int64) (value: int64) : int64 =
    let old = ptrRead64 addr
    ptrWrite64 addr value
    old
let structAt<'T> (addr: int64) : 'T = Unchecked.defaultof<'T>
let objAddr (_x: 'a) : int64 = 0L
let hostCtx : int64[] = Array.zeroCreate 64
let ctxRead64 (offset: int) : int64 = hostCtx.[offset / 8]
let mutable hostRsp = 0L
let cpuReadRsp () : int64 = hostRsp
let mutable hostCr0 = 0x80050033L
let cpuReadCr0 () : int64 = hostCr0
let cpuWriteCr0 (v: int64) : unit = hostCr0 <- v
let mutable hostCr3 = 0L
let cpuReadCr3 () : int64 = hostCr3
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
    // 1-2 MiB (below the 16 MiB floor), LoaderData, 16-60 MiB, 1 MiB at 2 GiB, 16 MiB at 4 GiB.
    desc 0 7 0x100000L 0x100L
    desc 1 2 0x200000L 0x800L
    desc 2 7 0x1000000L 0x2C00L
    desc 3 7 0x80000000L 0x100L
    desc 4 7 0x100000000L 0x1000L
    hostCtx.[5] <- 0x1000L
    hostCtx.[6] <- 5L
    hostCtx.[7] <- 48L
    hostRsp <- 0x1400000L   // 20 MiB: reserve window is [0, 52 MiB)
    pageInit ()
    printfn "P1 %d" totalPages
    printfn "P2 %d" freePages
    printfn "P3 %d" (int (int64 pageBitmapBase >>> 12))
    printfn "P4 %d" (pageAlloc () / 4096)
    let c5 = pageAllocContiguousP 1000
    printfn "P5 %d" (int (int64 c5 >>> 12))
    printfn "P6 %d" (int (int64 (pageAllocContiguousK 1015) >>> 12))
    let hi = pageAllocP ()
    printfn "P7 %d" (int (int64 hi >>> 12))
    printfn "P8 %d" freePages
    pageFreeP hi
    printfn "P9 %d" (freePages * 10 + pageIdxOfPaddr (paddrOf 0x100000000L))
    let wp = pageWpOff ()
    printfn "Q1 %d" (int ((hostCr0 >>> 16) &&& 1L) * 10 + int ((wp >>> 16) &&& 1L))
    pageWpRestore wp
    printfn "Q2 %d" (int ((hostCr0 >>> 16) &&& 1L))
    // (RC.29) Mapping attributes over fake page tables: split, rewrite, unmap, mapped-query.
    // Every low page is allocated by now (the next free one is at 2 GiB, outside host memory):
    // give back 16 pages of the P5 block and restart the next-fit search so the fake tables come from low memory.
    for i in 0 .. 15 do pageFreeP (paddrOf (int64 c5 + int64 i * 4096L))
    nextFreeHint <- 0
    let pml4 = pageAllocK ()
    kZero pml4 (4096 * 1<bytes>)
    hostCr3 <- int64 pml4
    let pdpt = pageTableEnsureK pml4
    let pd = pageTableEnsureK pdpt
    kWr64 pd (16 * 8 * 1<bytes>) (0x2000000L ||| 0x83L)     // 2 MiB WB large page at 32 MiB
    kWr64 pd (17 * 8 * 1<bytes>) (0x2200000L ||| 0x83L)
    let r1 = pageMapIdentityRangeP (paddrOf 0x2001000L) 4096 // UC inside the WB large page: split
    let pde16 = kRd64 pd (16 * 8 * 1<bytes>)
    let pt16 = kptrOf (pde16 &&& 0xFFFFF000L)
    printfn "M1 %d" (r1 * 10 + int ((pde16 >>> 7) &&& 1L))
    printfn "M2 %d" (int (kRd64 pt16 (8 * 1<bytes>) &&& 0xFFFL))
    printfn "M3 %d" (int (kRd64 pt16 0<bytes> &&& 0xFFFL))
    printfn "M4 %d" (int (kRd64 pt16 (8 * 1<bytes>) >>> 12))
    printfn "M5 %d" (pageAnyMappedP (paddrOf 0x2000000L) 4096 * 10 + pageAnyMappedP (paddrOf 0x3000000L) 4096)
    let r2 = pageMapIdentityRangeWbP (paddrOf 0x3000000L) 8192
    pageUnmapRangeP (paddrOf 0x3000000L) 4096
    printfn "M6 %d" (r2 * 100 + pageAnyMappedP (paddrOf 0x3000000L) 4096 * 10 + pageAnyMappedP (paddrOf 0x3001000L) 4096)
    let r3 = pageMapIdentityRangeWbP (paddrOf 0x2200000L) 4096 // same caching as the large page: kept
    printfn "M7 %d" (r3 * 10 + int ((kRd64 pd (17 * 8 * 1<bytes>) >>> 7) &&& 1L))
    pageMapIdentityRangeWbP (paddrOf 0x2001000L) 4096 |> ignore // present UC PTE rewritten to WB
    printfn "M8 %d" (int (kRd64 pt16 (8 * 1<bytes>) &&& 0xFFFL))
    // Reset for the allocator checks.
    kZero pageBitmapBase (bitmapBytes * 1<bytes>)
    freePages <- 0
EOF
{ echo "module PageTest"; echo "open PageRun"; cat "$W/body2.fs" "$W/body.fs"; echo "pinit ()"; echo "pt ()"; } > "$W/pagetest.fs"
cat > "$W/run.fsx" <<EOF
#load "$R/os/rbt_prelude.fs" "$W/hostprelude.fs" "$R/os/units.fs" "$R/os/raw.fs" "$R/os/addr.fs" "$W/basestub.fs" "$R/os/page.fs" "$W/run.fs" "$W/pagetest.fs"
EOF
(cd "$W" && timeout 600 dotnet fsi --quiet --nologo --define:ADDR64 "$W/run.fsx") > "$W/fsi.out" 2>&1
check "pageInit + allocator under int32 semantics (dotnet fsi, ADDR64, host prelude)" "$W/fsi.out" \
  "P1 11520 P2 2272 P3 13312 P4 13344 P5 13345 P6 14345 P7 524288 P8 255 P9 2559 Q1 1 Q2 1 M1 10 M2 19 M3 3 M4 8193 M5 10 M6 101 M7 11 M8 3 $want"

# 3. rbtc (opt-in until tools/build/rbt.pin moves past rbt fsc-os 99dea2c9: the pinned rbtc
#    rejects units of measure in addr.fs, "unsupported scalar conversion UnknownValue").
if [ -n "${RBTC_LAYER:-}" ]; then
  RAWF=""; for f in units raw; do [ -f "$R/os/$f.fs" ] && RAWF="$RAWF $R/os/$f.fs"; done
  cat > "$W/main.fs" <<'EOF'
module PageMain
let main (x: int) : int =
    if x > 100 then
        let p = pageAllocP ()
        pageFreeK (kvaOfPaddr p)
        pageMapIdentityRangeP p 8192 + logTailStartK logPersistBase 16384 x 4
    else bitmapTest x
EOF
  case "$RBTC_LAYER" in *.dll) RB=(dotnet "$RBTC_LAYER") ;; *) RB=("$RBTC_LAYER") ;; esac
  if "${RB[@]}" -o "$W/page.rbo" --define ADDR64 "$R/os/rbt_prelude.fs" $RAWF "$R/os/addr.fs" \
       "$W/basestub.fs" "$R/os/page.fs" "$W/main.fs" > "$W/rbtc.out" 2>&1; then
    echo "PASS: rbtc compiles page.fs (ADDR64)"
  else
    tail -15 "$W/rbtc.out"; echo "FAIL: rbtc page.fs"; fail=1
  fi
else
  echo "SKIP: rbtc part (set RBTC_LAYER=path/to/rbtc with units support)"
fi

if [ $fail -ne 0 ]; then echo "FAIL: test_page_int32"; exit 1; fi
echo "PASS: test_page_int32"
