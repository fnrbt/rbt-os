#!/usr/bin/env bash
# Buf capability audit (track M) over the OS boot logs under a directory,
# e.g. one check_all run: counts the [BUFCAP] lines the OS logged.
#   [BUFCAP] STRICT denied ...  a converted proc (bufCapStrict) used, retained,
#                               released or passed a buf it was not given -> FAIL
#   [BUFCAP] implicit ...       an unconverted path relied on the old implicit
#                               transfer (audit mode): reported, not failed
#   [BUFCAP] denied ...         enforce mode refused a use (reported)
# Prints a summary (per op and per pid / holder pid) and NOTE= for check_all.
# usage: scripts/bufcap_audit.sh DIR [NOTE_FILE]
set -uo pipefail
D=${1:?dir}; NOTE=${2:-}
mapfile -t LOGS < <(grep -rlas --include='*.log' --include='*.raw' --include='serial*' --include='*.txt' '\[BUFCAP\]' "$D" 2>/dev/null | sort)
OUT=$(python3 -I - "${LOGS[@]}" <<'PY'
import re, sys, collections
files = sys.argv[1:]
kinds = collections.Counter(); ops = collections.Counter(); who = collections.Counter(); strict = []
for f in files:
    for line in open(f, errors="replace"):
        i = line.find("[BUFCAP] ")
        if i < 0: continue
        l = line[i:].strip()
        if " op=" not in l: continue                       # summary lines
        kind = "STRICT" if "STRICT" in l else ("implicit" if "implicit" in l else "denied")
        if "(test)" in l: kind = "test"
        kinds[kind] += 1
        op = re.search(r"op=(\S+)", l); pid = re.search(r" pid=(-?\d+)", l); hp = re.search(r"holder-pid=(-?\d+)", l)
        ops[(kind, op.group(1) if op else "?")] += 1
        who[(kind, pid.group(1) if pid else "?", hp.group(1) if hp else "?")] += 1
        if kind == "STRICT": strict.append(f + ": " + l)
print("bufcap: logs=%d STRICT=%d implicit=%d denied=%d test=%d" % (len(files), kinds["STRICT"], kinds["implicit"], kinds["denied"], kinds["test"]), file=sys.stderr)
for (k, o), n in sorted(ops.items()): print("bufcap:   %-8s op=%-8s %d" % (k, o, n), file=sys.stderr)
for (k, p, h), n in sorted(who.items()): print("bufcap:   %-8s pid=%s holder-pid=%s %d" % (k, p, h, n), file=sys.stderr)
for s in strict[:20]: print("bufcap: STRICT " + s, file=sys.stderr)
print("NOTE=STRICT=%d implicit=%d (logged, first 64 per boot) denied=%d" % (kinds["STRICT"], kinds["implicit"], kinds["denied"]))
sys.exit(1 if kinds["STRICT"] else 0)
PY
); rc=$?
echo "$OUT"
[[ -n "$NOTE" ]] && echo "$OUT" > "$NOTE"
exit $rc
