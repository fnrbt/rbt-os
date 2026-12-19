#!/usr/bin/env bash
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
cache=$1
stem=$2/$4
dir=$(dirname -- "$stem")
mkdir -p "$dir"
python3 "$here/cpu/compile.py" "$cache" "$dir" "$3" "$4" "${@:5}"
python3 "$here/cpu/elf.py" "$stem.win.s" "$stem.elf.s"
cc -c "$stem.elf.s" -o "$stem.o"
