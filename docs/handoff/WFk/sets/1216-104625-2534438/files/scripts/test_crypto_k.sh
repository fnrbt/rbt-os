#!/usr/bin/env bash
# Claimed test (track WF, crypto typed twins): the crypto*K wrappers in
# os/crypto.fs take KPtr (os/addr.fs) arguments and reach the same intrinsics.
# Builds a .fsx from os/units.fs + os/raw.fs (as module Raw) + os/addr.fs + the twins
# section of os/crypto.fs (module headers stripped) plus checks, runs it with fsc's JIT
# mode (offsets are int<bytes> since RC.22):
#   HMAC-SHA256 RFC 4231 case 2 through cryptoHmacK (returns 32) == expected, == cryptoHmac,
#   cryptoCtEqK equal/unequal, cryptoRandFillK writes.
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" cryptok.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
{ sed '1,2d' "$R/os/units.fs"
  echo "module Raw ="; sed '1d' "$R/os/raw.fs" | sed 's/^/    /'
  sed '1,2d' "$R/os/addr.fs"
  sed -n '/^\/\/ Typed twins (track WF for C/,$p' "$R/os/crypto.fs" | grep -v '^//'
  cat <<'FSX'
let k0 = kScratch 128<bytes>          // raw zeroed layer memory (RC.28); offsets used: 0..103
let ckStr (k: KPtr) (s: string) =
    let mutable i = 0
    while i < s.Length do
        kWr8 k (i * 1<bytes>) (int s.[i])
        i <- i + 1
ckStr k0 "Jefe"
ckStr (kAdd k0 8<bytes>) "what do ya want for nothing?"
let feat = cryptoCpuFeatures ()
printfn "A %d" (cryptoHmacK 3 (kAdd k0 40<bytes>) k0 4 (kAdd k0 8<bytes>) 28 feat)
printfn "B %d" (kRd8 (kAdd k0 40<bytes>) 0<bytes> * 16777216 + kRd8 (kAdd k0 40<bytes>) 1<bytes> * 65536 + kRd8 (kAdd k0 40<bytes>) 2<bytes> * 256 + kRd8 (kAdd k0 40<bytes>) 3<bytes>)
printfn "C %d" (kRd8 (kAdd k0 40<bytes>) 31<bytes>)
printfn "D %d" (cryptoHmac 3 (kRaw (kAdd k0 72<bytes>)) (kRaw k0) 4 (kRaw (kAdd k0 8<bytes>)) 28 feat)
printfn "E %d" (cryptoCtEqK (kAdd k0 40<bytes>) (kAdd k0 72<bytes>) 32)
kWr8 (kAdd k0 72<bytes>) 5<bytes> (kRd8 (kAdd k0 72<bytes>) 5<bytes> ^^^ 1)
printfn "F %d" (cryptoCtEqK (kAdd k0 40<bytes>) (kAdd k0 72<bytes>) 32)
kWr32 (kAdd k0 72<bytes>) 0<bytes> 0
kWr32 (kAdd k0 72<bytes>) 4<bytes> 0
printfn "G %d" (cryptoRandFillK (kAdd k0 72<bytes>) 8 0)
printfn "H %d" (if kRd32 (kAdd k0 72<bytes>) 0<bytes> <> 0 || kRd32 (kAdd k0 72<bytes>) 4<bytes> <> 0 then 1 else 0)
FSX
} > "$W/crypto_k_test.fsx"
(cd "$W" && TMPDIR="$W" timeout 600 "$FSC" "$W/crypto_k_test.fsx") > "$W/out.txt" 2>&1
rc=$?
got=$(grep -aE '^[A-H] -?[0-9]+$' "$W/out.txt" | tr '\n' ' ')
# 5bdcc146 = 1541194054; last byte 0x43 = 67
want="A 32 B 1541194054 C 67 D 32 E 1 F 0 G 1 H 1 "
echo "got:  $got"
echo "want: $want"
if [[ $rc -eq 0 && "$got" == "$want" ]]; then echo "CRYPTO_K PASS"; exit 0; fi
grep -avE '^\s*\[[0-9]+\] ' "$W/out.txt" | tail -15
echo "CRYPTO_K FAIL (fsc rc=$rc)"; exit 1
