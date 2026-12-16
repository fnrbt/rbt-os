#!/usr/bin/env bash
# Claimed test (track RC, RC.22, RC.25, RC.26): retype_offsets.py rewrites plain-int KPtr offsets to int<bytes>, lists
# expressions for review, is idempotent, and --lint reports untyped literal offsets only (typed expressions are not false positives).
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" rotest.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
cat > "$W/a.fs" <<'G'
let a = kRd32 k 4
let b = kWr64 (kAdd base 16) 0x10 (int64 v)
let c = kRd8 (kptrOfObj s) (16 + i)
kCopy d s (n * 4)
let f = kAddL k 100L
let g = kRd32 k 4<bytes>  // kRd32 k 5
let x = kRd32 (kAdd k 8) (kRd32 k 0)
let n = kRd32 e (-4)
let m = kRd32 e -4
G
cat > "$W/want.fs" <<'G'
let a = kRd32 k 4<bytes>
let b = kWr64 (kAdd base 16<bytes>) 0x10<bytes> (int64 v)
let c = kRd8 (kptrOfObj s) ((16 + i) * 1<bytes>)
kCopy d s ((n * 4) * 1<bytes>)
let f = kAddL k 100L<bytes>
let g = kRd32 k 4<bytes>  // kRd32 k 5
let x = kRd32 (kAdd k 8<bytes>) ((kRd32 k 0<bytes>) * 1<bytes>)
let n = kRd32 e (-4<bytes>)
let m = kRd32 e (-4<bytes>)
G
python3 "$R/scripts/retype_offsets.py" "$W/a.fs" > "$W/rep.txt"
n=$(grep -c REVIEW "$W/rep.txt")
diff "$W/a.fs" "$W/want.fs" || { echo "RETYPE FAIL: rewrite differs"; exit 1; }
cp "$W/a.fs" "$W/b.fs"; python3 "$R/scripts/retype_offsets.py" "$W/b.fs" >/dev/null
cmp -s "$W/a.fs" "$W/b.fs" || { echo "RETYPE FAIL: not idempotent"; exit 1; }
python3 "$R/scripts/retype_offsets.py" --lint "$W/b.fs" >/dev/null || { echo "RETYPE FAIL: lint flags typed file"; exit 1; }
printf 'let a = kRd32 k 4\nlet r = kRd32\nlet t = kAdd x (i * periodBytes)\nkZero k ringBytes\n' > "$W/c.fs"
m=$(python3 "$R/scripts/retype_offsets.py" --lint "$W/c.fs" | wc -l)
echo "review=$n (want 3) lint=$m (want 1)"
[ "$n" = 3 ] && [ "$m" = 1 ] && { echo "RETYPE PASS"; exit 0; }
echo "RETYPE FAIL"; exit 1
