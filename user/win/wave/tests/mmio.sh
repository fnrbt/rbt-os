#!/usr/bin/env bash
# mmio.sh ABSOLUTE_OUT: run mmio.c on Wine's winmm.dll and on the prebuilt ABSOLUTE_OUT/winmm.dll.
# WINE is a command name or an absolute path (default: wine). WINEPREFIX is absolute (default:
# ABSOLUTE_OUT/wineprefix, which Wine creates and which is kept). WINESERVER is passed through to Wine.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: mmio.sh ABSOLUTE_OUT' >&2; exit 2; }
out=$1
wine=${WINE:-wine}
export WINEPREFIX=${WINEPREFIX:-$out/wineprefix} WINEDEBUG=${WINEDEBUG:--all}
[[ $wine != */* || $wine == /* ]] || { echo 'WINE must be a name or an absolute path' >&2; exit 2; }
[[ $WINEPREFIX == /* ]] || { echo 'WINEPREFIX must be absolute' >&2; exit 2; }
[[ -f $out/winmm.dll ]] || { echo "missing $out/winmm.dll" >&2; exit 2; }
command -v "$wine" >/dev/null || { echo "missing $wine" >&2; exit 2; }
unset DISPLAY WAYLAND_DISPLAY
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
work=$(mktemp -d "$out/.mmio.XXXXXXXX")
trap 'rm -rf "$work"' EXIT

mkdir "$work"/{builtin,custom}
TMPDIR=$work x86_64-w64-mingw32-gcc -std=gnu17 -O2 -Wall -Wextra -Werror -static-libgcc \
    "$here/mmio.c" -lwinmm -o "$work/builtin/mmio.exe"
cp "$work/builtin/mmio.exe" "$out/winmm.dll" "$work/custom/"

failed=0
# run builtin|custom WINMM_LOAD_ORDER SECONDS
run() {
    local status=0 off=mscoree,mshtml,winedbg.exe,winealsa.drv,wineoss.drv,winepulse.drv
    (cd "$work/$1" && WINEDLLOVERRIDES="$off=;winmm=$2" timeout -k 5 "$3" "$wine" ./mmio.exe "$1") || status=$?
    echo "$1: exit $status"
    [[ $status == 0 ]] || failed=1
}
run builtin b 180 # Wine may have to create the prefix first.
run custom n 60
exit "$failed"
