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
"${wincc[@]}" -c "$here/disassembly.c" -o "$work/consumer-disassembly.obj"
"${wincc[@]}" -c "$here/surfaces.c" -o "$work/consumer-surfaces.obj"
"${wincc[@]}" -c "$here/constants.c" -o "$work/consumer-constants.obj"
"${wincc[@]}" -c "$here/save.c" -o "$work/consumer-save.obj"
consumer=("$work/consumer.obj" "$work/consumer-disassembly.obj" "$work/consumer-surfaces.obj"
          "$work/consumer-constants.obj" "$work/consumer-save.obj")
link=(lld-link /machine:x64 /entry:TestMain /nodefaultlib /subsystem:windows /timestamp:0)

# --- behavior -------------------------------------------------------------------

# consumer.c defines the import slots of the process heap, and save.c those of the file functions, so
# this image has no imports.
"${link[@]}" /fixed /base:0x8000000000 /out:"$work/consumer.exe" \
    "${consumer[@]}" "$work/d3dx934-abi.obj" "$work/disassembly-abi.obj" "$work/surfaces-abi.obj" \
    "$work/constants-abi.obj" "$work/save-abi.obj" "$work/d3dx934-fs.obj"
clang -std=gnu2x -Wall -Wextra -Werror -O2 "$here/../../../d3d9/tests/texture-host.c" -o "$work/host"
# The host is shared and names its own consumer, and another file for lines above 10000, from which it
# subtracts that. Here they are those of disassembly.c, or if 10000, 20000 or 30000 more are left, of
# surfaces.c, constants.c or save.c. It has no trace to save.
status=0
"$work/host" "$work/consumer.exe" "$work/trace" 2>"$work/errors" || status=$?
sed -E 's/^texture-consumer\.c:/consumer.c:/
        s/^texture-formats\.c:1([0-9]{4}):/surfaces.c:\1:/
        s/^texture-formats\.c:2([0-9]{4}):/constants.c:\1:/
        s/^texture-formats\.c:3([0-9]{4}):/save.c:\1:/
        s/^(surfaces|constants|save)\.c:0+/\1.c:/
        s/^texture-formats\.c:/disassembly.c:/' "$work/errors" >&2
[[ $status == 0 ]] || { echo "consumer.c: exited with status $status (139 is a memory fault)" >&2; exit "$status"; }

# --- the built library ------------------------------------------------------------

"${link[@]}" /out:"$work/linked.exe" "${consumer[@]}" "$work/d3dx9_34.lib"
objdump -p "$work/d3dx9_34.dll" >"$work/dll.txt"
objdump -p "$work/linked.exe" >"$work/exe.txt"
expected='D3DXCreateBuffer D3DXCreateCubeTexture D3DXCreateTexture D3DXCreateVolumeTexture'
expected+=' D3DXDisassembleShader D3DXFillTexture D3DXFilterTexture D3DXFloat32To16Array'
expected+=' D3DXGetShaderConstantTable D3DXGetShaderInputSemantics D3DXLoadSurfaceFromMemory'
expected+=' D3DXLoadSurfaceFromSurface D3DXSaveSurfaceToFileA D3DXSaveTextureToFileA'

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
[[ $exports == "14 $expected" ]] || fail "unexpected exports: $exports"

# The sorted names of all imported functions and DLLs in objdump's output $1. Rows of an import
# table start with the address of the name.
imports_of() {
    awk '
        /DLL Name:/ { print $NF; table = 1; next }
        !NF { table = 0 }
        table && $1 ~ /^[0-9a-f]+$/ { print $NF }
    ' "$1" | sort | xargs
}
imports=$(imports_of "$work/dll.txt")
[[ $imports == 'CloseHandle CreateFileA GetLastError GetProcessHeap HeapAlloc HeapFree WriteFile kernel32.dll' ]] ||
    fail "unexpected imports of the DLL: $imports"
imports=$(imports_of "$work/exe.txt")
[[ $imports == "$expected d3dx9_34.dll" ]] || fail "unexpected imports of the consumer: $imports"

echo 'd3dx9_34 consumer passed; exports and imports are exact'
