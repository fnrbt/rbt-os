#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
python3 -I - "$work/raw" <<'PY'
import sys
with open(sys.argv[1], 'wb') as f:
    for sector in range(601):
        f.write(bytes((sector * 13 + byte * 3) % 256 for byte in range(512)))
PY
python3 -I scripts/hv_cow_image.py create "$work/raw" "$work" --slots 68
python3 -I scripts/hv_cow_image.py create "$work/raw" "$work/alien" --slots 68
dotnet fsi --nologo --quiet scripts/hv_cow_file_test.fsx "$work"
python3 -I scripts/hv_cow_image.py sector "$work/cow-base.img" "$work/disk1.img" 7 >"$work/sector"
python3 -I - "$work/sector" <<'PY'
import sys
with open(sys.argv[1], 'rb') as f:
    if f.read() != bytes([0xc4]) * 512:
        raise SystemExit('FAIL: offline read did not find the persisted sector')
PY
