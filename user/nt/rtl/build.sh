#!/bin/sh
# Compile pinned ReactOS RTL units and their freestanding bindings.
set -eu
if [ "$#" -lt 1 ] || [ "$#" -gt 2 ]; then echo "usage: $0 ABSOLUTE_OUTPUT_DIR [host|win64]" >&2; exit 2; fi
case "$1" in /*) out=$1;; *) echo 'output directory must be absolute' >&2; exit 2;; esac
mode=${2:-host}
case "$mode" in host|win64) ;; *) echo 'target must be host or win64' >&2; exit 2;; esac
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
mkdir -p "$out"
work=$(mktemp -d "$out/.rtl.XXXXXXXX")
trap 'rm -rf "$work"' EXIT HUP INT TERM
export TMPDIR=$work

while read -r hash path; do
    case "$path" in
        sdk/include/*) dest="$work/include/${path##*/}";;
        *) dest="$work/${path##*/}";;
    esac
    bash "$here/../reactos-source.sh" "$path" "$hash" "$dest"
done < "$here/sources.sha256"

# Keep just the routines that have no heap, OEM tables, or boot services.
# These definitions start two lines before the function name.
body() {
    awk -v name="$2" '
        $0 ~ "^" name "\\(" { print a; print b; active=1 }
        active { print; if ($0 == "}") { done=1; exit } }
        { a=b; b=$0 }
        END { if (!done) exit 1 }
    ' "$work/$1"
}
{
    body nlsboot.c RtlpUpcaseUnicodeChar
    body nlsboot.c RtlUpcaseUnicodeChar
    body unicode.c RtlInitUnicodeString
    body unicode.c RtlCompareUnicodeString
    body libsupp.c RtlImageNtHeaderEx
} > "$work/selected.inc"

set -- -std=c11 -ffreestanding -O2 -I"$here" -I"$here/crt" -isystem "$work" -isystem "$work/include"
if [ "$mode" = win64 ]; then
    clang --target=x86_64-pc-windows-msvc -fno-stack-protector -fno-unwind-tables \
        -fno-asynchronous-unwind-tables "$@" -c "$here/unit.c" -o "$out/rtl.obj"
else
    "${CC:-cc}" "$@" -c "$here/unit.c" -o "$out/rtl.o"
    mkdir -p "$out/rtl-include"
    cp "$work/include/"*.h "$out/rtl-include/"
fi
