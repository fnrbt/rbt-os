#!/usr/bin/env bash
# Claimed test (track RB3): the `#if RBT` bodies of os/rt.fs and os/rt_boot.fs type-check and lower
# with the pinned rbtc (--kernel --define RBT --define ADDR64): rbt_prelude + the layer files up to
# rt.fs + a probe main that calls spawnProc/spawnWith (HeapEntry pass-through), switchFromIdle,
# startCpu, roots, cleaner kinds (with adopt), gcCollect/gcStats/policy, boot info, fsharpEntry1/2,
# isrFsharp with a [<NoAlloc>]-checked handler ([<NoAllocArg>]). Nothing undefined.
# page.fs and base.fs are not rbt-clean yet (int32 port in progress): a check-only stand-in provides
# the names rt.fs uses from them (pageAlloc, pageAllocContiguous(K), pageFreeK, pageGuardP,
# pageMapIdentityRangeWbP, put*).
set -u
R=$(cd "$(dirname "$0")/.." && pwd)
if [ -z "${RBTC:-}" ] || [ ! -f "$RBTC" ]; then echo "FAIL: RBTC not set or missing (pinned rbtc required)"; exit 1; fi
case "$RBTC" in *.dll) RUN=(dotnet "$RBTC") ;; *) RUN=("$RBTC") ;; esac
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" rtrbt.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
cat > "$W/standin.fs" <<'FS'
[<AutoOpen>]
module Standin
let pageAlloc () : int64 = 0L
let pageAllocContiguous (n: int) : int64 = 0L
let pageAllocContiguousK (n: int) : KPtr = kptrOf 0L
let pageFreeK (k: KPtr) : unit = ()
let pageGuardP (p: PAddr) (bytes: int) : unit = ()
let pageMapIdentityRangeWbP (p: PAddr) (bytes: int) : int = 0
let putS (s: string) : unit = ()
let putd (x: int) : unit = ()
let putx (x: int) : unit = ()
let putc (x: int) : unit = ()
let nl () : unit = ()
FS
cat > "$W/probe.fs" <<'FS'
module RtProbe
open RcAttrs
let worker (n: int64) : unit =
    let s = rootAlloc<int64 list> ()
    rootSet s [ n ]
    let k = cleanerKind (fun t -> ())
    cleanerAdd [ n; 2L ] k 7L |> ignore
    gcCollect ()
    rtGcSafePoint ()
    rtGcPolicy 4096L<bytes>
    gcPressureAdd 65536L<bytes>
    gcPressureAdd -65536L<bytes>
    rootFree s
    yieldProc ()
[<NoAlloc>]
let isrHandler () = ()
let stubsProbe (x: int64) : int64 =
    if x > 1000L then isrFsharp 42<vector> isrHandler
    let e = if x > 1000L then fsharpEntry1 "e" (fun a -> a + 1L) else codeOf 0L
    let e2 = if x > 1000L then fsharpEntry2 "e2" (fun a b -> a + b) else codeOf 0L
    let r = if x > 1000L then callCode1 e 3L + callCode2 e2 1L 2L else 0L
    if x > 1000L then fsharpEntryFree e
    if x > 1000L then excStubsInstall ()
    let po = int64 (procOfContext x)
    let k = cleanerKindWithAdopt (fun t -> ()) (fun t c -> ())
    r + po + int64 (cleanerKindIndex k)
let main (x: int64) : int64 =
    let pid = if x > 1000L then spawnProc "w" 0 (heapSize 262144L<bytes>) 0L<bytes> (fun () -> worker 1L) else 0<pid>
    let pid2 = if x > 1000L then spawnWith "w2" 0 (heapSize 262144L<bytes>) 0L<bytes> 5L worker else 0<pid>
    if x > 2000L then switchFromIdle 0 pid
    if x > 3000L then startCpu 1 (heapSize 262144L<bytes>) (fun () -> worker 2L)
    let st = gcStats ()
    int64 pid + int64 pid2 + int64 st.Collections + int64 (cleanersDrain ()) + int64 (bootGopW ()) + int64 (bootRsdp ())
    + int64 (gcCleanersLiveAll ()) + (if rtProcRunnable pid then 1L else 0L) + int64 (gcUsedBytes ()) + stubsProbe x
FS
O="$R/os"
if (cd "$W" && "${RUN[@]}" -o "$W/k.rbo" --kernel --define ADDR64 --define RBT \
      "$O/rbt_prelude.fs" "$O/rc_attrs.fs" "$O/units.fs" "$O/raw.fs" "$O/addr.fs" "$O/time.fs" "$O/hw.fs" "$O/stubs.fs" \
      "$W/standin.fs" "$O/rt_str.fs" "$O/rt_boot.fs" "$O/rt.fs" "$W/probe.fs") > "$W/out.txt" 2>&1 \
   && grep -q '^undefined:' "$W/out.txt" && [ -s "$W/k.rbo" ] \
   && ! awk '/^undefined:/{f=1;next} f&&NF&&!/^\[/' "$W/out.txt" | grep -q .; then
  echo "PASS: rbtc compiles rt.fs/rt_boot.fs RBT bodies (nothing undefined)"
else
  grep -v jit-codegen "$W/out.txt" | tail -15; echo "FAIL: test_rt_rbt"; exit 1
fi
