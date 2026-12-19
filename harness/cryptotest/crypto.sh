#!/usr/bin/env bash
# Track C: differential/vector suites, advisory timing, and the 35 standard
# host checks through the native routines, with and without forced GC.
set -euo pipefail
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
cd "$R"
DN=tools/build/dn
DLL=harness/cryptotest/bin/Debug/net10.0/CryptoTest.dll
"$DN" build harness/cryptotest/CryptoTest.fsproj -nodeReuse:false -v q
"$DN" "$DLL" | tail -3
# Advisory constant-time smoke test (dudect-style Welch t).
"$DN" "$DLL" timing | grep '^timing' || true
"$DN" "$DLL" host
"$DN" "$DLL" host-gc
echo 'crypto: PASS'
