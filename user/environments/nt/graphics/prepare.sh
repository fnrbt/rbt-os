#!/usr/bin/env bash
# Usage: bash prepare.sh OUT
# Projects the production D3d9.fs into OUT/D3d9.fs without its native export annotations, so the
# environment calls it directly and publishes none of its entry points. All other lines are verbatim.
# Also generates OUT/NtRejections.fs, the unsupported device methods, from unsupported.h and the SDK.
set -euo pipefail
export LC_ALL=C

die() { echo "prepare.sh: $*" >&2; exit 1; }

[[ $# == 1 && $1 == /* && -d $1 ]] || die "usage: bash prepare.sh OUT (absolute existing directory)"
out=${1%/}
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
source=$here/../../../win/d3d9/D3d9.fs
[[ -f $source && -r $source ]] || die "missing $source"
[[ ! $out/D3d9.fs -ef $source ]] || die "OUT must not be the production source directory"

annotation='^\[<System\.Runtime\.InteropServices\.UnmanagedCallersOnly(EntryPoint="D3d9[A-Za-z0-9_]*")>\]$'

rm -f "$out/D3d9.fs"
work=$(mktemp "$out/D3d9.XXXXXX")
trap 'rm -f "$work"' EXIT

grep -q "$annotation" "$source" || die "no export annotations in $source"
sed "/$annotation/d" "$source" >"$work"
if grep -n 'UnmanagedCallersOnly' "$work" >&2; then
    die "unhandled export annotations in $source"
fi
mv "$work" "$out/D3d9.fs"

rm -f "$out/NtRejections.fs"
python3 -B "$here/reject.py" "$here/../../../win/d3d9/unsupported.h" \
    /usr/x86_64-w64-mingw32/include/d3d9.h "$out/NtRejections.fs"
