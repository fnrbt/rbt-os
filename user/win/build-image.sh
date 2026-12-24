#!/usr/bin/env bash
set -euo pipefail
check=0
out=""
case $# in
    0) ;;
    1) if [[ $1 == --check ]]; then check=1; else out=$1; fi ;;
    *) echo 'usage: build-image.sh [--check | OUTPUT_RBP2]' >&2; exit 2 ;;
esac
cd "$(dirname "$0")"
out=${out:-../../.cache/nt-images/win-client.rbp2}
out=$(realpath -m -- "$out")
work=$(mktemp -d "${TMPDIR:-$PWD}/.win-image.XXXXXXXX")
work=$(cd "$work" && pwd)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work PYTHONDONTWRITEBYTECODE=1

./build-client.sh "$work"
clang -target x86_64-linux-gnu -DWIN64 -c ../components/bridge.S -o "$work/WIN64.o"
llvm-objcopy -O binary -j .text "$work/WIN64.o" "$work/WIN64.bin"
python3 package.py "$work/client.exe" "$work/user32.dll" "$work/WIN64.bin" "$work/win-client.rbp2"
if [[ $check == 1 ]]; then
    python3 test_pe.py "$work/client.exe" "$work/user32.dll" "$work/WIN64.bin"
else
    mkdir -p "$(dirname "$out")"
    mv "$work/win-client.rbp2" "$out"
fi
