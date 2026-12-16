#!/bin/bash
# Claim for tools/build/rbt.pin: the pinned rbtc ($RBTC, set by b from the pin) compiles a small
# F# program with a string literal and an array to a .rbo plus its F# runtime companion module,
# and (--kernel) the kernel stubs, leaving nothing undefined.
set -e
[ -n "$RBTC" ] || { echo "FAIL: RBTC not set (b exports it when tools/build/rbt.pin exists)"; exit 1; }
d=$(mktemp -d "$PWD/.rbtc-pin.XXXXXX")
trap 'rm -rf "$d"' EXIT
cat > "$d/p.fs" <<'FS'
module P
let mutable keep = "hello"
let main (x: int) : int =
    let a : int[] = Array.zeroCreate (x + 4)
    a.[1] <- x
    keep <- "world"
    a.Length + a.[1]
FS
out=$("$RBTC" --kernel -o "$d/p.rbo" --entry main --arg 3 "$d/p.fs" 2>&1) || { echo "$out"; echo "FAIL: rbtc"; exit 1; }
echo "$out"
[ -s "$d/p.rbo" ] && [ -s "$d/p.runtime.rbo" ] && [ -s "$d/p.kernel.rbo" ] || { echo "FAIL: missing p.rbo, p.runtime.rbo or p.kernel.rbo"; exit 1; }
bad=$(echo "$out" | sed -n '/^undefined:/,$p' | tail -n +2 | cat)
[ -z "$bad" ] || { echo "FAIL: unexpected undefined symbols: $bad"; exit 1; }
echo "PASS: pinned rbtc $(cat tools/build/rbt.pin 2>/dev/null | cut -c1-12)"
