#!/usr/bin/env bash
set -euo pipefail

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
cache=$1
work=$2
bash "$here/build.sh" "$cache" "$work"
cc -m64 -std=c11 -O2 -Wall -Wextra -Werror -fPIE -pie -pthread -Wl,-z,text \
    "$here/test.c" "$work/nt.o" -o "$work/test"
"$work/test"
