#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
: "${RBTC:?run under tools/build/b run}"
work=$(mktemp -d "$PWD/user/components/.operator.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work
compiler=("$RBTC")
if [[ $RBTC == *.dll ]]; then compiler=(dotnet "$RBTC"); fi
"${compiler[@]}" -o "$work/client.rbo" --entry main lib/protocols/vm_words.fs user/components/operator.fs
clang -target x86_64-linux-gnu -c user/components/operator.S -o "$work/bridge.o"
llvm-objcopy -O binary -j .text "$work/bridge.o" "$work/bridge.bin"
dotnet fsi --exec user/components/operator.fsx "$work/client.rbo" "$work/bridge.bin" > "$work/operator_image.fs"
case ${1:-} in
    --check) cmp "$work/operator_image.fs" harness/probes/operator_image.fs ;;
    '') mv "$work/operator_image.fs" harness/probes/operator_image.fs ;;
    *) echo 'usage: build-operator.sh [--check]' >&2; exit 2 ;;
esac
