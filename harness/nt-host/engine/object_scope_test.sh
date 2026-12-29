#!/usr/bin/env bash
# Host regression test of NtObjectScope.fs. Compiles it as the engine needs it, a freestanding
# Windows object, and runs that machine code natively. Needs rbtc, clang on PATH for rbtc, a C
# compiler and binutils: no engine build and no cache.
set -euo pipefail
[[ $# == 0 ]] || { echo 'usage: object_scope_test.sh' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: object scope test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
here=$(cd "$(dirname "$0")" && pwd)
rbtc=${RBTC:-$here/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work

"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/scope.obj" "$here/NtObjectScope.fs"
undefined=$(nm -u "$work/scope.obj")
[[ -z $undefined ]] || { echo "NtObjectScope.fs is not freestanding: $undefined" >&2; exit 1; }
# An ELF program has no image base for the Windows unwind tables. The code is unchanged.
objcopy -R .pdata -R .xdata "$work/scope.obj" "$work/host.obj"
"${CC:-gcc}" -std=gnu11 -O1 -g -Wall -Wextra -Werror \
    -o "$work/object_scope_test" "$here/object_scope_test.c" "$work/host.obj"
timeout -s KILL 30 "$work/object_scope_test"
