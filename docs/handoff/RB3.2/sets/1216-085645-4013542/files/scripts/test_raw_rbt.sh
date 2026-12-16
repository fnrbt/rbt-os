#!/usr/bin/env bash
# Claimed test (track RB3): os/raw.fs's `#if RBT` native-host wrappers (procEntryAddr, closureThunkWrite,
# callRaw1..3, rootSet/rootGet/rootClear, cleanerAdd, gcCollect, heapWindowInit, copyGraph,
# heapEntrySlots) compile with the pinned rbtc: rbt_prelude + rc_attrs + units + raw + a probe that calls
# every wrapper through Raw (incl. a [<HeapEntry>] pass-through to Raw.heapEntrySlots for unit -> unit and
# 'R -> unit entries), --kernel --define RBT --define ADDR64, nothing undefined.
set -u
R=$(cd "$(dirname "$0")/.." && pwd)
if [ -z "${RBTC:-}" ] || [ ! -f "$RBTC" ]; then echo "FAIL: RBTC not set or missing (pinned rbtc required)"; exit 1; fi
case "$RBTC" in *.dll) RUN=(dotnet "$RBTC") ;; *) RUN=("$RBTC") ;; esac
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" rawrbt.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
cat > "$W/probe.fs" <<'FS'
module RawRbtProbe
open RcAttrs
let spawnLike (dst: int64) ([<HeapEntry>] entry: unit -> unit) : int64 =
    let run () = entry (); Raw.cli ()
    Raw.copyGraph run dst (Raw.heapEntrySlots entry)
let spawnWithLike (dst: int64) (root: 'R) ([<HeapEntry>] entry: 'R -> unit) : int64 =
    let run () = entry root
    Raw.copyGraph run dst (Raw.heapEntrySlots entry)
let mutable counter = 0L
let main (x: int64) : int64 =
    let f (a: int64) = a + x
    Raw.rootSet 3L f
    let g : int64 -> int64 = Raw.rootGet 3L
    let n = Raw.cleanerAdd [ 1; 2 ] 0x51L
    let live = Raw.gcCollect ()
    Raw.rootClear 3L
    let t = if x > 1000L then (Raw.closureThunkWrite x x; Raw.callRaw1 x 1L + Raw.callRaw2 x 1L 2L + Raw.callRaw3 x 1L 2L 3L) else 0L
    let c = if x > 1000L then spawnLike x (fun () -> counter <- counter + 1L) + spawnWithLike x 5L (fun v -> counter <- counter + v) + Raw.heapWindowInit x x x x x x else 0L
    g 1L + n + (if live > 0L then 1L else 0L) + t + c + Raw.procEntryAddr () * 0L + Raw.closureEntryAddr () * 0L + Raw.ctxRead64 -24 * 0L + Raw.ctxBase () * 0L
FS
if (cd "$W" && "${RUN[@]}" -o "$W/p.rbo" --kernel --define ADDR64 --define RBT \
      "$R/os/rbt_prelude.fs" "$R/os/rc_attrs.fs" "$R/os/units.fs" "$R/os/raw.fs" "$W/probe.fs") > "$W/out.txt" 2>&1 \
   && grep -q '^undefined:' "$W/out.txt" && [ -s "$W/p.rbo" ]    && ! awk '/^undefined:/{f=1;next} f&&NF&&!/^\[/' "$W/out.txt" | grep -q .; then
  echo "PASS: rbtc compiles raw.fs's RBT wrappers (nothing undefined)"
else
  grep -v jit-codegen "$W/out.txt" | tail -15; echo "FAIL: test_raw_rbt"; exit 1
fi
