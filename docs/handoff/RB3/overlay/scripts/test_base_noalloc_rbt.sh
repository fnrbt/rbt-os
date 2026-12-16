#!/usr/bin/env bash
# Claimed test (track RB3, base.fs port): the console output is the panic path, so under rbt it must
# stay [<NoAlloc>]-clean. The pinned rbtc (--kernel --define RBT --define ADDR64) compiles the layer
# files up to base.fs plus a probe that passes a function calling putc/putd/putx/putx32/putx16/putx8/
# nl/putcNow/putFlush to a [<NoAllocArg>] parameter, so rbtc checks that whole call graph for
# allocation, putS included (rt_str.fs reads code units with strCharUnchecked). Also: base.fs uses no raw intrinsics
# (port/ptr/xchg/objAddr): the layer (hw.fs, addr.fs, rt_str.fs) only.
set -u
R=$(cd "$(dirname "$0")/.." && pwd)
fail=0
if grep -nE '\b(portOut8|portIn8|portOut16|portIn16|portOut32|portIn32|ptrRead(8|16|32|64)|ptrWrite(8|16|32|64)|cpuXchg64|objAddr)\b' "$R/os/base.fs" | grep -v '^\s*[0-9]*:\s*//' | grep -v '://'; then
  echo "FAIL: base.fs uses raw intrinsics (use hw.fs / addr.fs / rt_str.fs)"; fail=1
fi
if [ -z "${RBTC:-}" ] || [ ! -f "$RBTC" ]; then echo "FAIL: RBTC not set or missing (pinned rbtc required)"; exit 1; fi
case "$RBTC" in *.dll) RUN=(dotnet "$RBTC") ;; *) RUN=("$RBTC") ;; esac
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" basenoalloc.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
cat > "$W/probe.fs" <<'FS'
module BaseNoAllocProbe
let take ([<RcAttrs.NoAllocArg>] f: int -> unit) = f 1
[<NoAlloc>]
let console (x: int) =
    putc 65
    putS "panic: \u00e9\n"
    putd x
    putd (-x)
    putx x
    putx32 x
    putx16 x
    putx8 x
    nl ()
    putcNow 10
    putFlush ()
let main (x: int64) : int64 = take console; 0L
FS
O="$R/os"
if (cd "$W" && "${RUN[@]}" -o "$W/k.rbo" --kernel --define ADDR64 --define RBT \
      "$O/rbt_prelude.fs" "$O/rc_attrs.fs" "$O/units.fs" "$O/raw.fs" "$O/addr.fs" "$O/time.fs" "$O/hw.fs" \
      "$O/stubs.fs" "$O/mem.fs" "$O/rt_str.fs" "$O/base.fs" "$W/probe.fs") > "$W/out.txt" 2>&1 \
   && grep -q '^undefined:' "$W/out.txt" && [ -s "$W/k.rbo" ] \
   && ! awk '/^undefined:/{f=1;next} f&&NF&&!/^\[/' "$W/out.txt" | grep -q .; then
  echo "PASS: base.fs console output compiles under rbt and is [<NoAlloc>]-clean"
else
  grep -v jit-codegen "$W/out.txt" | tail -15; echo "FAIL: base.fs console under rbt"; fail=1
fi
[ $fail -eq 0 ] && echo "PASS: test_base_noalloc_rbt" || { echo "FAIL: test_base_noalloc_rbt"; exit 1; }
