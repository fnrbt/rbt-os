#!/bin/bash
# Crypto routines (Crypto*.fs): differential/vector harness on the host, then
# the fsc intrinsics end to end (compiler/tests/test_crypto_host.fsx), normal and GC torture.
set -eo pipefail
R=$(cd "$(dirname "$0")/../.." && pwd)
cd "$R"
tools/build/dn build harness/cryptotest/CryptoTest.fsproj -nodeReuse:false -v q
dotnet harness/cryptotest/bin/Debug/net10.0/CryptoTest.dll | tail -3
# advisory constant-time smoke test (dudect-style Welch t); reported, never fails the claim
dotnet harness/cryptotest/bin/Debug/net10.0/CryptoTest.dll timing | grep '^timing' || true
FSC=$(tools/build/b path fsc | tail -1)
for t in 0 1; do
    out=$(FSC_GC_TORTURE=$t tools/build/b slot -- "$FSC" compiler/tests/test_crypto_host.fsx 2>&1 | grep '^crypto host' || true)
    echo "torture=$t: $out"
    echo "$out" | grep -q 'pass=35 fail=0'
done
echo "crypto: PASS"
