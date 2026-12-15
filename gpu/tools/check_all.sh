#!/usr/bin/env bash
# Quick end-to-end check: build, run in-process tests, and round-trip every
# .ll fixture in tests/ against the LLVM oracle.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

dotnet build src/Gpu.fsproj -nologo -v q > /dev/null
echo "[check] build ok"

dotnet run --project src/Gpu.fsproj -- test
echo "[check] in-process tests ok"

for ll in tests/*.ll; do
    tools/llvm_roundtrip.sh "$ll" /tmp/gpu-roundtrip > /dev/null
    echo "[check] roundtrip $(basename "$ll" .ll) ok"
done

echo "[check] all green"
