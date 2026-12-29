#!/usr/bin/env bash
# Internal helper: compile and link from scratch in OUTDIR, using toolchain pins
# from b run. The caller holds the build slot.
set -euo pipefail
D=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
R=$(cd "$D/../.." && pwd)
: "${RBTC:?run this harness with tools/build/b run}"
: "${OSIMG:?run this harness with tools/build/b run and the osimg pin}"
[[ $# == 3 ]] || { echo 'Usage: image_build.sh OUTDIR (--files-from MANIFEST | --standalone SOURCE)' >&2; exit 2; }
W=$(realpath -m "$1")
case $2 in
    --files-from)
        list=$(bash "$R/scripts/os_files.sh" --compile "$W/contracts" "$3")
        [[ -n $list ]] || { echo "FAIL: empty manifest $3" >&2; exit 1; }
        sources=("$R/os/rbt_prelude.fs")
        SRC_ROOT=$(dirname "$(realpath -e "$R/os")")
        while IFS= read -r f; do
            if [[ $f == os/rbt_prelude.fs ]]; then continue; fi
            if [[ $f == /* ]]; then sources+=("$f"); else sources+=("$SRC_ROOT/$f"); fi
        done <<< "$list"
        ;;
    --standalone) sources=("$(realpath "$3")") ;;
    *) echo "FAIL: invalid image source option $2" >&2; exit 2 ;;
esac
mkdir -p "$W"
cd "$W"
export TMPDIR="$PWD"
# Repeated builds must never link a companion left over from the previous run.
rm -f k.rbo k.kernel.rbo k.runtime.rbo k.crypto.rbo image.efi
"$RBTC" --kernel --entry main --define RBT --define ADDR64 -o "$PWD/k.rbo" "${sources[@]}"
objects=(k.rbo k.kernel.rbo k.runtime.rbo)
if [[ -e k.crypto.rbo ]]; then objects+=(k.crypto.rbo); fi
for obj in "${objects[@]}"; do
    [[ -s $obj ]] || { echo "FAIL: rbtc did not write $obj" >&2; exit 1; }
done
dotnet "$OSIMG" link -o "$PWD/image.efi" "${objects[@]}"
[[ -s image.efi ]] || { echo 'FAIL: osimg did not write image.efi' >&2; exit 1; }
