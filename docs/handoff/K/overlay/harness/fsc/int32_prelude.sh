#!/bin/bash
# fsc --int32 prelude (P2a): (1) compiler/Int32Prelude.fs declares the same
# stubs and signatures as os/rbt_prelude.fs (minus its header and its
# `// rbt-only` stubs; skipped while os/rbt_prelude.fs is not in the tree);
# (2) compiler/tests/test_int32_prelude.fsx runs under --int32 (int64
# addresses, ADDR64 defined) and (3) does not type-check without it.
# usage: harness/fsc/int32_prelude.sh [FSC_DLL]  (default bin/Debug/net10.0/fsc.dll)
set -u
ROOT="${FSC_ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)}"
F="${1:-$ROOT/bin/Debug/net10.0/fsc.dll}"
W="${WORKDIR:-$(mktemp -d "${TMPDIR:-$ROOT/.cache}/i32pre.XXXXXX")}"; mkdir -p "$W"
fail=0
if [[ -f "$ROOT/os/rbt_prelude.fs" ]]; then
    python3 - "$ROOT/compiler/Int32Prelude.fs" "$ROOT/os/rbt_prelude.fs" <<'PY' || fail=1
import sys, re
def stubs(lines):
    # [(name, attribute line, declaration line, rbt-only)]
    out, attr = [], None
    for l in lines:
        s = re.sub(r"\s+", " ", l.strip())
        if s.startswith("[<CompilerIntrinsic"):
            attr = s; continue
        if s.startswith(("let ", "type ", "inherit ")):
            m = re.match(r"(?:let|type) (?:inline )?(?:private )?([A-Za-z_0-9']+)", s)
            name = m.group(1) if m else s
            only = attr is not None and "rbt-only" in attr
            pending = attr is not None and "pending-rbt" in attr
            a = re.sub(r"\s*//.*$", "", attr) if attr else ""
            out.append((name, a, s, only, pending))
            attr = None
    return out
fsc = stubs(open(sys.argv[1]).read().split('"""')[1].split("\n"))
rbt = stubs(open(sys.argv[2]).read().split("\n"))
# rbt-only stubs are rbt's own; a name fsc has too (rbt not yet unmarked) is skipped on both sides
skip = {n for (n, _, _, o, _) in rbt if o}
# fsc stubs marked `// pending-rbt` (fsc lands first, rbt_prelude.fs follows in
# a set chained after it) may be missing from rbt_prelude.fs; once present they
# must match like any other stub
rbtNames = {x[0] for x in rbt}
fscPending = {x[0] for x in fsc if x[4]} - rbtNames
skip |= fscPending
a = [x[1] + " " + x[2] for x in fsc if x[0] not in skip]
b = [x[1] + " " + x[2] for x in rbt if x[0] not in skip]
if a != b:
    import difflib
    print("int32_prelude: FAIL: compiler/Int32Prelude.fs differs from os/rbt_prelude.fs:")
    for d in list(difflib.unified_diff(b, a, "os/rbt_prelude.fs", "Int32Prelude.fs", lineterm="", n=0))[:40]: print("  " + d)
    sys.exit(1)
print("int32_prelude: parity with os/rbt_prelude.fs ok (%d declaration lines)" % len(a))
PY
else
    echo "int32_prelude: os/rbt_prelude.fs not in the tree, parity check skipped"
fi
T="$ROOT/compiler/tests/test_int32_prelude.fsx"
(cd "$W" && TMPDIR="$W" timeout 600 dotnet "$F" --int32 "$T" > "$W/on.log" 2>&1 < /dev/null)
grep -q "int32 prelude ok" "$W/on.log" || { echo "int32_prelude: FAIL: --int32 run"; tail -8 "$W/on.log"; fail=1; }
(cd "$W" && TMPDIR="$W" timeout 600 dotnet "$F" "$T" > "$W/off.log" 2>&1 < /dev/null)
grep -q "int32 prelude ok" "$W/off.log" && { echo "int32_prelude: FAIL: the int32 sample also compiled without --int32"; fail=1; }
(( fail == 0 )) && echo "int32_prelude: PASS"
exit $fail
