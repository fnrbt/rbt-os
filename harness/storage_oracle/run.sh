#!/usr/bin/env bash
# Run under tools/build/b run: run.sh [nvme-vtd|ahci-vtd|nvme-amdvi|ahci-amdvi|nvme-recovery|ahci-recovery ...]
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
: "${HOSTFILES_KEY:?run under tools/build/b run}"
base=${WORKDIR:-$ROOT/.cache/storage-oracle}
mkdir -p "$base"
base=$(cd "$base" && pwd)
out=$(mktemp -d "$base/corpus.XXXXXXXX")
echo "Storage comparison artifacts: $out"
cases=("$@")
((${#cases[@]})) || cases=(nvme-vtd ahci-vtd nvme-amdvi ahci-amdvi nvme-recovery ahci-recovery)
rc=0
for case_name in "${cases[@]}"; do
    case $case_name in
        nvme-vtd|ahci-vtd|nvme-amdvi|ahci-amdvi|nvme-recovery|ahci-recovery) ;;
        *) echo "Unknown case: $case_name" >&2; exit 2 ;;
    esac
    device=${case_name%%-*}; fault=${case_name#*-}; model=intel
    [[ $fault != amdvi ]] || model=amd
    case_dir=$out/$case_name
    mkdir -p "$case_dir/linux" "$case_dir/native"
    echo "=== $case_name: Linux ==="
    if ! WORKDIR="$case_dir/linux" bash "$ROOT/harness/iommu/run.sh" "$model" "$device"; then
        echo "$case_name: FAIL (Linux oracle)"; rc=1; continue
    fi
    linux=("$case_dir"/linux/iommu-"$model"-"$device".*)
    echo "=== $case_name: native ==="
    if ! WORKDIR="$case_dir/native" bash "$ROOT/scripts/storage/test_storage.sh" "q35-$case_name"; then
        echo "$case_name: FAIL (native oracle)"; rc=1; continue
    fi
    native=("$case_dir"/native/storage.*/"q35-$case_name")
    options=(); [[ $fault != recovery ]] || options+=(--recovery)
    if python3 -I "$ROOT/harness/storage_oracle/compare.py" "$device" "$model" "${linux[0]}" "${native[0]}" "${options[@]}" > "$case_dir/comparison.json"; then
        echo "$case_name: PASS (shared read/write; see comparison.json for fault coverage)"
    else
        echo "$case_name: FAIL (comparison)"; rc=1
    fi
done
exit "$rc"
