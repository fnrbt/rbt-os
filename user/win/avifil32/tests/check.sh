#!/usr/bin/env bash
# Run one Win64 consumer under Wine, first against Wine's own avifil32.dll and then against the
# avifil32.dll of a build.sh output. The first run checks the consumer, not our DLL.
#   WINE=/private/headless/wine WINESERVER=/private/headless/wineserver bash check.sh ABSOLUTE_OUT
#
# WINESERVER is optional. WINEPREFIX defaults to a directory in the build output. The consumer writes
# its own AVI files. No display or audio device is used.
set -euo pipefail
usage() { echo "check.sh: $*" >&2; exit 2; }
[[ $# == 1 && $1 == /* ]] || usage 'usage: check.sh ABSOLUTE_OUT'
built=$1
for name in avifil32.dll avifil32.lib; do
    [[ -f $built/$name ]] || usage "missing $built/$name: run build.sh first"
done
# Command names, or paths from the caller's directory.
wine=${WINE:-wine}
if [[ $wine == */* && $wine != /* ]]; then wine=$PWD/$wine; fi
tools=(x86_64-w64-mingw32-gcc x86_64-w64-mingw32-objdump timeout "$wine")
if [[ ${WINESERVER:-} ]]; then
    if [[ $WINESERVER == */* && $WINESERVER != /* ]]; then WINESERVER=$PWD/$WINESERVER; fi
    export WINESERVER
    tools+=("$WINESERVER")
fi
for tool in "${tools[@]}"; do
    command -v "$tool" >/dev/null || usage "$tool is missing (WINE and WINESERVER name the Wine to use)"
done
export WINEPREFIX=${WINEPREFIX:-$built/wineprefix}
[[ $WINEPREFIX == /* ]] || usage 'WINEPREFIX must be absolute'
[[ ! $WINEPREFIX -ef ${HOME:-}/.wine ]] || usage 'WINEPREFIX must not be the default prefix'
mkdir -p "$WINEPREFIX"
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d "$built/.check.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work

# Rows are "[   0] NAME", or "[   0] +base[   1]  0000 NAME" since binutils 2.39. The address table
# also has exports without a name.
tables=$(LC_ALL=C x86_64-w64-mingw32-objdump -p "$built/avifil32.dll")
exports=$(awk '
    /^Export Address Table/ { table = "addresses"; next }
    /^\[Ordinal\/Name Pointer\] Table/ { table = "names"; next }
    !/^[ \t]*\[ *[0-9]+\]/ { table = ""; next }
    table == "addresses" { ++addresses }
    table == "names" { ++names; print $NF }
    END { if (addresses != names) print "(" addresses + 0 " addresses, " names + 0 " names)" }
' <<<"$tables" | LC_ALL=C sort)
expected='AVIFileGetStream
AVIFileInit
AVIFileOpenA
AVIFileRelease
AVIStreamGetFrame
AVIStreamGetFrameClose
AVIStreamGetFrameOpen
AVIStreamInfoA
AVIStreamRelease'
[[ $exports == "$expected" ]] || { echo "avifil32.dll: unexpected exports: $exports" >&2; exit 1; }
imports=$(awk '/^[ \t]*DLL Name:/ { print tolower($NF) }' <<<"$tables")
[[ $imports == kernel32.dll ]] || { echo "avifil32.dll: unexpected import DLLs: $imports" >&2; exit 1; }
echo 'PASS: exports and imports'

mkdir "$work/builtin" "$work/native"
x86_64-w64-mingw32-gcc -std=gnu17 -O2 -Wall -Wextra -Werror -static-libgcc \
    "$here/consumer.c" "$built/avifil32.lib" -o "$work/builtin/consumer.exe"
cp "$work/builtin/consumer.exe" "$built/avifil32.dll" "$work/native/"

# The last override of a DLL counts. Without mscoree and mshtml, a new prefix does not offer to install
# Mono and Gecko. Without its drivers, Wine cannot reach an audio device.
overrides="mscoree,mshtml,winemenubuilder.exe=;${WINEDLLOVERRIDES:+$WINEDLLOVERRIDES;}winealsa.drv,winepulse.drv,wineoss.drv,winemidi.drv,winemac.drv=;avifil32="
export WINEDEBUG=${WINEDEBUG:--all}
unset DISPLAY WAYLAND_DISPLAY

# run KIND OVERRIDE
run() {
    local status=0
    echo "== $1"
    cd "$work/$1" || return
    WINEDLLOVERRIDES=$overrides$2 timeout -k 5 300 "$wine" ./consumer.exe "$1" </dev/null || status=$?
    [[ $status == 0 ]] || echo "FAIL: $1: consumer.exe exited with status $status (1: failed check, 2: wrong DLL, 124: timeout, others: crash or Wine itself)" >&2
    return "$status"
}
result=0
run builtin b || result=1
run native n || result=1
exit "$result"
