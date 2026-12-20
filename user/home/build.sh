#!/usr/bin/env bash
set -euo pipefail
out=$(realpath -m -- "${1:?output directory}")
cd "$(dirname "$0")/../.."
mkdir -p "$out"
compiler=("${RBTC:-$(tools/build/b path rbtc)}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
sources=(--entry main user/boxes/Port.fs user/home/Program.fs)
"${compiler[@]}" -o "$out/home.rbo" "${sources[@]}"
"${compiler[@]}" --define STUDIO -o "$out/studio.rbo" "${sources[@]}"
bash tools/managed-rbo/composit.sh --emit "$out/Composit.rbo"
