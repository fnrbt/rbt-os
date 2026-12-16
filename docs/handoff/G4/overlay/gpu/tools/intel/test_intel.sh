#!/usr/bin/env bash
# gpu/tools/intel/test_intel.sh [FILTER]: build gpu/ (artifacts under
# a fresh dir under <repo>/.cache/gpu-intel-test, gpu/ itself is not written) and run the Intel
# test suite against the Mesa corpora (tests/intel/corpus/gen = Gfx12.0 ADL,
# gen125 = Gfx12.5 DG2).  FILTER defaults to "gen12" (all Gen12.x tests).
set -euo pipefail
GPU="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
ROOT="$(cd "$GPU/.." && pwd)"
# A fresh artifacts dir per run, built here: a shared dir lets concurrent
# trees race, and a pool build does not copy back outputs under .cache, so a
# stale Gpu.dll from an earlier run would be tested (seen: 306 tests of an
# older tree passing for a newer one).
mkdir -p "$ROOT/.cache/gpu-intel-test"
RUN="$(mktemp -d "$ROOT/.cache/gpu-intel-test/run.XXXXXX")"
trap 'rm -rf "$RUN"' EXIT
ART="$RUN/art"
mkdir -p "$ART"
B_REMOTE_BUILD=off "$ROOT/tools/build/dn" build "$GPU/src/Gpu.fsproj" -c Debug --artifacts-path "$ART" \
    -nodeReuse:false -v:q -nologo > "$ART/../build.log" 2>&1 \
    || { tail -40 "$ART/../build.log"; echo "test_intel: FAIL: build"; exit 1; }
GPU_INTEL_CORPUS="$GPU/tests/intel/corpus/gen" dotnet "$ART/bin/Gpu/debug/Gpu.dll" test "${1:-gen12}" \
    > "$ART/../test.log" 2>&1 || true
grep -v '^  ok' "$ART/../test.log" | tail -20
if grep -q ' test(s) passed$' "$ART/../test.log" && ! grep -q 'FAIL' "$ART/../test.log"; then
    echo "test_intel: PASS ($(grep -c '^  ok' "$ART/../test.log") ok)"
else
    echo "test_intel: FAIL"; exit 1
fi
