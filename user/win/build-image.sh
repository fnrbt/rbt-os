#!/usr/bin/env bash
set -euo pipefail
check=0
out=""
profile=()
for arg in "$@"; do
    if [[ ( $arg == --d3d9 || $arg == --d3d11 || $arg == --vertices ) && ${#profile[@]} == 0 ]]; then
        profile=("$arg")
    elif [[ $arg == --check && $check == 0 && -z $out ]]; then check=1
    elif [[ $arg != -* && $check == 0 && -z $out ]]; then out=$arg
    else echo 'usage: build-image.sh [--d3d9 | --d3d11 | --vertices] [--check | OUTPUT_RBP2]' >&2; exit 2
    fi
done
# build-client.sh runs from this directory; keep a relative override meaningful.
if [[ ${RBTC:-} == */* && $RBTC != /* ]]; then export RBTC=$PWD/$RBTC; fi
cd "$(dirname "$0")"
out=${out:-../../.cache/nt-images/win-client.rbp2}
out=$(realpath -m -- "$out")
work=$(mktemp -d "${TMPDIR:-$PWD}/.win-image.XXXXXXXX")
work=$(cd "$work" && pwd)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work PYTHONDONTWRITEBYTECODE=1

./build-client.sh "$work" "${profile[@]}"
clang -target x86_64-linux-gnu -DWIN64 -c ../components/bridge.S -o "$work/WIN64.o"
llvm-objcopy -O binary -j .text "$work/WIN64.o" "$work/WIN64.bin"
inputs=("$work/client.exe" "$work/user32.dll" "$work/WIN64.bin")
options=()
case ${profile[0]:-} in
    --d3d9) inputs+=("$work/d3d9.dll") ;;
    --d3d11) options=(--d3d11 "$work/d3d11.dll" --dxgi "$work/dxgi.dll") ;;
    --vertices) inputs+=("$work/d3d9.dll"); options=(--kernel32 "$work/kernel32.dll") ;;
esac
python3 package.py "${inputs[@]}" "$work/win-client.rbp2" "${options[@]}"
if [[ $check == 1 ]]; then
    case ${profile[0]:-} in
        --d3d11) inputs+=("$work/d3d11.dll" "$work/dxgi.dll") ;;
        --vertices) inputs+=("$work/kernel32.dll") ;;
    esac
    python3 test_pe.py "${inputs[@]}"
else
    mkdir -p "$(dirname "$out")"
    mv "$work/win-client.rbp2" "$out"
fi
