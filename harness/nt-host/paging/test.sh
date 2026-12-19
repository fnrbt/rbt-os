#!/usr/bin/env bash
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
cache=$(realpath -- "$1")
mkdir -p -- "$2"
work=$(realpath -- "$2")
export TMPDIR=$work
ulimit -c 0
bash "$here/build.sh" "$cache" "$work" linux
cc -O2 -Wall -Wextra -Werror -fPIE -pie -Wl,-z,text "$here/linux.c" "$work/paging.o" -o "$work/paging"
timeout 8s "$work/paging"
