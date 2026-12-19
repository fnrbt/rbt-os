#!/usr/bin/env bash
set -euo pipefail
case $#:${1:-} in
    0:|1:--check) ;;
    *) echo 'usage: build-image.sh [--check]' >&2; exit 2 ;;
esac
cd "$(dirname "$0")"
work=$(mktemp -d "${TMPDIR:-$PWD}/.win-image.XXXXXXXX")
work=$(cd "$work" && pwd)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work PYTHONDONTWRITEBYTECODE=1

./build-client.sh "$work"
clang -target x86_64-linux-gnu -DWIN64 -c ../components/bridge.S -o "$work/WIN64.o"
llvm-objcopy -O binary -j .text "$work/WIN64.o" "$work/WIN64.bin"
python3 package.py "$work/client.exe" "$work/user32.dll" "$work/WIN64.bin" > "$work/win_image.fs"
if [[ ${1:-} == --check ]]; then
    python3 test_pe.py "$work/client.exe" "$work/user32.dll" "$work/WIN64.bin"
    cmp "$work/win_image.fs" ../../os/win_image.fs
else
    mv "$work/win_image.fs" ../../os/win_image.fs
fi
