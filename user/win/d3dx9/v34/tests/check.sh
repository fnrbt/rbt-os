#!/usr/bin/env bash
# Run an SDK consumer natively against the objects of d3dx9_34.dll, then link it against the import
# library and inspect both images. The DLL itself is never run.
#   bash check.sh
# RBTC is as in ../build.sh. Also needs binutils' objdump with pei-x86-64 support.
set -euo pipefail
[[ $# == 0 ]] || { echo 'usage: check.sh' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: d3dx9_34 consumer test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
export LC_ALL=C
here=$(cd "$(dirname "$0")" && pwd)
source "$here/../build.sh"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
fail() { echo "d3dx9_34: $*" >&2; exit 1; }

build_d3dx9_34 "$work"
"${wincc[@]}" -c "$here/consumer.c" -o "$work/consumer.obj"
link=(lld-link /machine:x64 /entry:TestMain /nodefaultlib /subsystem:windows /timestamp:0)

# --- behavior -------------------------------------------------------------------

"${link[@]}" /fixed /base:0x8000000000 /out:"$work/consumer.exe" \
    "$work/consumer.obj" "$work/d3dx934-abi.obj" "$work/d3dx934-fs.obj"
clang -std=gnu2x -Wall -Wextra -Werror -O2 "$here/../../../d3d9/tests/texture-host.c" -o "$work/host"
# The host is shared and names its own consumer. It has no trace to save here.
status=0
"$work/host" "$work/consumer.exe" "$work/trace" 2>"$work/errors" || status=$?
sed 's/^texture-consumer\.c:/consumer.c:/' "$work/errors" >&2
[[ $status == 0 ]] || { echo "consumer.c: exited with status $status (139 is a memory fault)" >&2; exit "$status"; }

# --- the built library ------------------------------------------------------------

"${link[@]}" /out:"$work/linked.exe" "$work/consumer.obj" "$work/d3dx9_34.lib"
objdump -p "$work/d3dx9_34.dll" >"$work/dll.txt"
objdump -p "$work/linked.exe" >"$work/exe.txt"
expected='D3DXCreateCubeTexture D3DXCreateTexture D3DXCreateVolumeTexture D3DXFillTexture'
expected+=' D3DXFloat32To16Array D3DXGetShaderInputSemantics'

# Rows of the export tables start with an ordinal in brackets. The number of addresses comes
# first, as an export without a name is only in that table.
exports=$(awk '
    /^Export Address Table/ { table = "address"; next }
    /^\[Ordinal\/Name Pointer\] Table/ { table = "name"; next }
    !NF { table = "" }
    /^[ \t]*\[ *[0-9]+\]/ {
        if (table == "address") ++addresses
        else if (table == "name") names = names " " $NF
    }
    END { print addresses + 0 names }
' "$work/dll.txt")
[[ $exports == "6 $expected" ]] || fail "unexpected exports: $exports"
grep -Eq '^Entry 1 0+ 0+ Import Directory' "$work/dll.txt" || fail 'the DLL has imports'

# Rows of an import table start with the address of the name.
imports=$(awk '
    /DLL Name:/ { print $NF; table = 1; next }
    !NF { table = 0 }
    table && $1 ~ /^[0-9a-f]+$/ { print $NF }
' "$work/exe.txt" | sort | xargs)
[[ $imports == "$expected d3dx9_34.dll" ]] || fail "unexpected imports of the consumer: $imports"

echo 'd3dx9_34 consumer passed; exports and imports are exact'
