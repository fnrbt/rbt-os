#!/usr/bin/env bash
# Compile NtObjectScope.fs for the desktop split's kernel. Writes NtObjectScope.obj.new
# to the caller's directory, or fails and leaves none there.
set -euo pipefail
[[ $# == 0 ]] || { echo 'usage: object_scope.sh' >&2; exit 2; }
here=$(cd "$(dirname "$0")" && pwd)
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-$here/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
out=$PWD/NtObjectScope.obj.new
rm -f "$out"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
"$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/scope.obj" "$here/NtObjectScope.fs"
[[ -s $work/scope.obj ]] || { echo 'object_scope.sh: the compiler wrote no object' >&2; exit 1; }
mv "$work/scope.obj" "$out"
