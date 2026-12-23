#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RBT_DIR="${RBT_COMPILER_DIR:-$ROOT/../rbt-compiler}"
if [[ -d "$ROOT/.cache/rbt-compiler-sysv/stdlib" ]]; then
    STD_DIR="${STDLIB_DIR:-$ROOT/.cache/rbt-compiler-sysv/stdlib}"
else
    STD_DIR="${STDLIB_DIR:-$RBT_DIR/stdlib}"
fi
RBTC="${RBTC_BIN:-$("$ROOT/tools/build/b" path rbtc)}"
OUT="${1:-$ROOT/.cache/Rbt.Stdlib.rbo}"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

cat > "$WORK/stdlib_entry.fs" <<'EOF'
module RbtStdlibEntry
let main () = 0L
EOF

mkdir -p "$(dirname "$OUT")"
"$RBTC" -o "$OUT" --entry main \
    "$STD_DIR/BitConverter.fs" \
    "$STD_DIR/Calendar.fs" \
    "$STD_DIR/Collections.fs" \
    "$STD_DIR/Math.fs" \
    "$STD_DIR/Trig.fs" \
    "$STD_DIR/Text.fs" \
    "$STD_DIR/BigInt.fs" \
    "$STD_DIR/Json.fs" \
    "$STD_DIR/Compression.fs" \
    "$WORK/stdlib_entry.fs"

echo "Built shared stdlib: $OUT ($(wc -c < "$OUT") bytes)"
