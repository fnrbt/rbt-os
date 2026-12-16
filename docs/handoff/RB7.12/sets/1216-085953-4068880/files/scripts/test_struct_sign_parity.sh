#!/bin/bash
# Claim (RB7/RB8 for RC/main): [<Struct>]/[<RawOverlay>] field reads follow the same rules under fsc
# and rbt. ONE source, compiler/tests/struct_signed_parity.fs (the cases of K's
# compiler/tests/test_struct_signed.fsx as a scalar program), runs under:
#   1. fsc (JIT): the source plus a driver that passes a buffer and prints the result and words.
#   2. rbt: `rbtc --run` (rbt fsc-os, ## 50) with os/rbt_prelude.fs, -d ADDR64. Uses $RBTC_RUN, else
#      $RBTC when it has --run (the pin after RC bumps it past that commit); SKIP otherwise.
# Both must print the expected readbacks (words 8..29: int/int16/sbyte/int<sid> sign-extend,
# byte/uint16/uint32/[<Bits>] stay zero-extended, a signed [<Bits 32>] sign-extends) and, when both ran, identical raw words 0..7
# (the same layout: int<sid> is 4 bytes).
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
SRC="$R/compiler/tests/struct_signed_parity.fs"
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" signpar.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
want="result 0 w0 0 w1 -36169534507319297 w2 -4294901762 w3 68719476729 w4 -17179869189 w5 0 w6 0 w7 0 w8 -4 w9 1 w10 -2 w11 -3 w12 254 w13 65534 w14 4294967294 w15 -7 w16 15 w17 2147483647 w18 -2147483648 w19 -1 w20 -2 w21 -1 w22 32767 w23 -1 w24 127 w25 4294967295 w26 255 w27 4294967295 w28 -5 w29 4294967291"
fail=0
norm() { grep -E '^(result|w[0-9]+) -?[0-9]+$' "$1" | tr '\n' ' ' | sed 's/ $//'; }

# 1. fsc
{ sed '1d' "$SRC"; cat <<'FSX'

let parityBuf = Array.zeroCreate<int64> 64
let parityRes = main (int64 (objAddr parityBuf + 16))
printfn "result %d" parityRes
let mutable parityI = 0
while parityI < 30 do
    printfn "w%d %d" parityI (ptrRead64 (objAddr parityBuf + 16 + parityI * 8))
    parityI <- parityI + 1
FSX
} > "$W/fsc_drv.fsx"
(cd "$W" && TMPDIR="$W" timeout 600 "$FSC" "$W/fsc_drv.fsx") > "$W/fsc.out" 2>&1
got=$(norm "$W/fsc.out")
if [ "$got" = "$want" ]; then echo "PASS: fsc"; else
  echo "FAIL: fsc"; echo "  want: $want"; echo "  got:  $got"; tail -5 "$W/fsc.out"; fail=1; fi

# 2. rbt
RB="${RBTC_RUN:-}"
if [ -z "$RB" ] && [ -n "${RBTC:-}" ] && "$RBTC" 2>&1 | grep -q -- '--run'; then RB="$RBTC"; fi
if [ -n "$RB" ]; then
  case "$RB" in *.dll) RBC=(dotnet "$RB") ;; *) RBC=("$RB") ;; esac
  (cd "$W" && timeout 600 "${RBC[@]}" --run --buffer 512 --dump 30 -d ADDR64 "$R/os/rbt_prelude.fs" "$SRC") > "$W/rbt.out" 2>&1
  rgot=$(norm "$W/rbt.out")
  if [ "$rgot" = "$want" ]; then echo "PASS: rbt"; else
    echo "FAIL: rbt"; echo "  want: $want"; echo "  got:  $rgot"; tail -5 "$W/rbt.out"; fail=1; fi
  [ "$rgot" = "$got" ] && echo "PASS: fsc and rbt print the same words" || { echo "FAIL: fsc and rbt differ"; fail=1; }
else
  echo "SKIP: rbt part (no rbtc with --run: set RBTC_RUN, or wait for the rbt.pin bump)"
fi
[ $fail -eq 0 ] && echo "PASS: test_struct_sign_parity" || { echo "FAIL: test_struct_sign_parity"; exit 1; }
