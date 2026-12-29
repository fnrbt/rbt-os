#!/usr/bin/env bash
# Build rbtcap.dll and librbtcap.a with the module cache's private cross compiler.
# The cache is only read, except that the output may be in its engine-amd64/out, where
# engine/build.sh stages the DLL.
# RBT_CAP_COMPILER overrides rbtc; RBT_CAP_BASE the image base.
set -euo pipefail
[[ $# == 2 && $1 = /* && $2 = /* ]] || {
    echo 'usage: build.sh ABSOLUTE_MODULE_CACHE ABSOLUTE_OUTPUT' >&2
    exit 2
}
fail() { echo "rbtcap build: $*" >&2; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath -e -- "$1")
out=$(realpath -m -- "$2")
case "$out/" in
    "$cache/engine-amd64/out/"*) ;;
    "$cache/"*) fail 'output must be outside the module cache or in its engine-amd64/out';;
esac
case "$cache/" in "$out/"*) fail 'output must not contain the module cache';; esac

base=${RBT_CAP_BASE:-0x8003dc0000}
[[ $base =~ ^0x[0-9a-fA-F]{1,12}$ ]] && (( base > 0 && base % 65536 == 0 )) ||
    fail "RBT_CAP_BASE must be a nonzero 64 KiB aligned hexadecimal address: $base"

compiler=${RBT_CAP_COMPILER:-$here/../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
[[ -f $compiler ]] || fail "missing compiler $compiler (set RBT_CAP_COMPILER)"
compiler=$(realpath -e -- "$compiler")
rbtc=("$compiler")
if [[ $compiler == *.dll ]]; then rbtc=(dotnet "$compiler"); fi

cross=$cache/tools/usr/bin/x86_64-w64-mingw32
source "$here/sdk.sh"
[[ -x $cross-gcc && -f $sdk/psdk/windows.h ]] ||
    fail 'expected a populated module cache from user/nt/modules/build.sh'

mkdir -p "$out"
work=$(mktemp -d "$out/.rbtcap.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
cp "$here"/{rbtcap.fs,ntio.c,client.h,picker.h,rbtcap.def} "$work/"
cd "$work"
export TMPDIR=$work PATH="$cache/tools/usr/bin:$PATH" SOURCE_DATE_EPOCH=0 LC_ALL=C

"${rbtc[@]}" --shared --no-heap --target x86_64-windows --emit-obj -o rbtcap.obj rbtcap.fs
[[ -s rbtcap.obj ]] || fail 'the compiler did not write rbtcap.obj'

"$cross-gcc" "${sdk_flags[@]}" -fno-ident "-ffile-prefix-map=$work=." -c ntio.c -o ntio.obj
"$cross-gcc" -nostdlib -shared -s \
    -Wl,--entry,0,--image-base,"$base",--dynamicbase,--nxcompat \
    -Wl,--no-insert-timestamp,--disable-auto-import,--no-undefined \
    -Wl,--out-implib,librbtcap.a \
    rbtcap.obj ntio.obj rbtcap.def -lntdll -o rbtcap.dll
# ld leaves .idata writable; the desktop requires an immutable IAT. --preserve-dates
# keeps the linker's zero timestamp when objcopy rewrites the header.
"$cross-objcopy" --preserve-dates \
    --set-section-flags .idata=alloc,load,readonly,data,contents rbtcap.dll
[[ $("$cross-objdump" -h -j .idata rbtcap.dll) == *READONLY* ]] || fail '.idata is not read-only'
pe=$(od -An -tu4 -j60 -N4 rbtcap.dll)
stamp=$(od -An -tu4 -j$((pe + 8)) -N4 rbtcap.dll)
(( stamp == 0 )) || fail "nonzero PE timestamp: $stamp"
# Clear the archive member times.
"$cross-objcopy" --enable-deterministic-archives librbtcap.a

# Exactly the public entries, and no import but ntdll.
"$cross-objdump" -p rbtcap.dll > pe.txt
imports=$(awk '/DLL Name:/ { print tolower($NF) }' pe.txt)
[[ $imports == ntdll.dll ]] || fail "unexpected imports: ${imports//$'\n'/ }"
# Only bracketed ordinal rows are entries; an export without a name is listed as #ORDINAL.
exports=$(awk '
    /^Export Address Table -- / { table = "address"; next }
    /^\[Ordinal\/Name Pointer\] Table -- / { table = "name"; next }
    !NF { table = "" }
    table && /^[ \t]*\[ *[0-9]+\] \+base\[ *[0-9]+\]/ {
        ordinal = $0
        sub(/^.*\+base\[ */, "", ordinal)
        sub(/\].*$/, "", ordinal)
        if (table == "address") address[ordinal] = 1
        else { named[ordinal] = 1; print $NF }
    }
    END { for (ordinal in address) if (!(ordinal in named)) print "#" ordinal }
' pe.txt | sort | xargs)
[[ $exports == 'RbtChoose RbtClock RbtEnumPick RbtInfo RbtLog RbtPick' ]] || fail "unexpected exports: $exports"

mv -f rbtcap.dll librbtcap.a "$out/"
sha256sum "$out/rbtcap.dll" "$out/librbtcap.a"
