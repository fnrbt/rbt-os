#!/usr/bin/env bash
# Usage: bash test.sh OUT
# OUT (absolute) holds librbt_posix.so.1, its facades, exports.tsv and
# rbt-posix-root.rsp. Run inside the private x86_64 Linux image.
set -euo pipefail
export LC_ALL=C

[[ $# -eq 1 && $1 == /* ]] || { echo "usage: bash test.sh /abs/OUT" >&2; exit 2; }
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
cd -- "$1"

expect() { # label actual expected
  [[ $2 == "$3" ]] && return
  printf 'FAIL %s\n--- actual\n%s\n--- expected\n%s\n' "$1" "$2" "$3" >&2
  exit 1
}

# The unchanged SDK source; its quoted includes resolve beside it.
clang -std=gnu11 -O2 -fPIC -ffreestanding -fno-builtin \
  -ffunction-sections -fdata-sections \
  -c "$here/../../gpu-c/demos/upstream/matrix.c" -o matrix.o

echo '{ global: mat4_identity; mat4_transpose; local: *; };' > matrix.map
# shellcheck disable=SC2016  # $ORIGIN is for the loader, not the shell
ld -shared --gc-sections --version-script=matrix.map \
  -z defs -z now -z noexecstack -rpath '$ORIGIN' -L. \
  -o matrix.so matrix.o \
  --as-needed @rbt-posix-root.rsp -l:libc.musl-x86_64.so.1

needed=$(readelf -dW matrix.so | sed -n 's/.*(NEEDED).*\[\(.*\)\].*/\1/p' | sort)
expect DT_NEEDED "$needed" $'libc.musl-x86_64.so.1\nlibrbt_posix.so.1'

# Exact dynamic symbols: also proves the sin/cos users were collected.
symbols=$(readelf --dyn-syms -W matrix.so |
  awk '$7 == "UND" && $8 != "" { print "U", $8 }
       $7 ~ /^[0-9]+$/         { print "D", $8 }' | sort)
expect 'dynamic symbols' "$symbols" \
  $'D mat4_identity\nD mat4_transpose\nU memcpy@RBT_POSIX_1.0'
echo "ok link: both DT_NEEDED, memcpy@RBT_POSIX_1.0, unrelated sections dropped"

python3 -E -B "$here/probe.py"
