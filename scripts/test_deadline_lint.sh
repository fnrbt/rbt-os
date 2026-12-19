#!/usr/bin/env bash
# Claimed test (track RC, RC.21): the Deadline opacity lint accepts layer-style use and rejects unwrapping,
# forging, arithmetic and comparison outside time.fs.
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" dltest.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
cat > "$W/good.fs" <<'G'
let d = deadlineInMs 50L<ms>
let mutable e = deadlineNever
e <- deadlineNext d 100L<us>
let f = d
if deadlinePassed d then ()
let r = remainingUs d
let g (x: Deadline) = deadlinePassed x
let mutable private nextScan = deadlineNever
type Timer = { mutable Due: Deadline }
let initial = { Due = deadlineNever }
let s = "a < d" // d < e in a comment
G
cat > "$W/bad.fs" <<'B'
let d = deadlineInMs 50L<ms>
let x = int64 d
let y = d + 5L<deadline>
if d < e then ()
let z = compare d e
let w = 7L<deadline>
let q (x: Deadline) = x > 0L<deadline>
let mutable private nextScan = deadlineNever
if nextScan = deadlineNever then ()
type Timer = { mutable Due: Deadline }
let forged = { Due = nextScan + 1L }
B
python3 "$R/scripts/check_deadline_opaque.py" "$W/good.fs" || { echo "DEADLINE-LINT FAIL: good file rejected"; exit 1; }
n=$(python3 "$R/scripts/check_deadline_opaque.py" "$W/bad.fs" | grep -c '^FAIL')
echo "bad-file findings: $n (want 10)"
cp "$W/bad.fs" "$W/time.fs"
python3 "$R/scripts/check_deadline_opaque.py" "$W/time.fs" >/dev/null || { echo "DEADLINE-LINT FAIL: time.fs not exempt"; exit 1; }
[ "$n" = 10 ] && { echo "DEADLINE-LINT PASS"; exit 0; }
echo "DEADLINE-LINT FAIL"; exit 1
