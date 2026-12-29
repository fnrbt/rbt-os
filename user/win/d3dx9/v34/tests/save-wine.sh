#!/usr/bin/env bash
# Optional: check the files that D3DXSaveSurfaceToFileA and D3DXSaveTextureToFileA of our d3dx9_34.dll and
# of Wine's builtin one write, for the synthetic images in save-wine.c.
#   cd user/win/d3dx9/v34/tests
#   WINE=/absolute/wine WINEPREFIX=/absolute/private/temporary/directory bash save-wine.sh
# To observe only Wine's, without building ours or needing RBTC:
#   SAVE_ORACLE=1 WINE=/absolute/wine WINEPREFIX=/absolute/private/temporary/directory bash save-wine.sh
#
# WINEPREFIX must exist and be dedicated to tests. If it is empty, Wine initializes it. WINESERVER
# and the rest of the environment pass through, and the caller stops the server.
# There is no window or Direct3D device, and the program gets no display. All files are written to a
# temporary directory, which is removed.
#
# RBTC is as in ../build.sh. Also needs x86_64-w64-mingw32-gcc with its d3dx9_34 import library.
set -euo pipefail
usage() { echo "save-wine.sh: $*" >&2; exit 2; }
[[ $# == 0 ]] || usage 'takes no arguments'
[[ ${WINE:-} == /* && -f $WINE && -x $WINE ]] || usage 'WINE must be the absolute path of an executable'
[[ ${WINEPREFIX:-} == /* && -d $WINEPREFIX ]] || usage 'WINEPREFIX must be an existing absolute directory'
[[ ! $WINEPREFIX -ef ${HOME:-}/.wine ]] || usage 'WINEPREFIX must not be the default prefix'
oracle=${SAVE_ORACLE:-0}
[[ $oracle == [01] ]] || usage 'SAVE_ORACLE must be 0 or 1'
command -v x86_64-w64-mingw32-gcc >/dev/null || usage 'x86_64-w64-mingw32-gcc is not in PATH'
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# The program's directory has no d3dx9_34.dll. Ours is there under another name.
mkdir "$work/run"
arguments=()
if [[ $oracle == 1 ]]; then
    arguments=(--oracle)
else
    bash "$here/../build.sh" "$work/built"
    cp "$work/built/d3dx9_34.dll" "$work/run/rbt_d3dx9_34.dll"
fi
x86_64-w64-mingw32-gcc -std=gnu17 -O2 -Wall -Wextra -Werror "$here/save-wine.c" \
    -o "$work/run/save.exe" -ld3dx9_34 -lole32

# As in wine.sh. WIC, which Wine's d3dx9_34 and the PNG check use, must be the builtin one too.
export WINEDLLOVERRIDES='d3dx9_34,*d3dx9_34,d3d9,*d3d9,windowscodecs,*windowscodecs=b;rbt_d3dx9_34,*rbt_d3dx9_34=n;mscoree,mshtml='
export WINEDEBUG=${WINEDEBUG:-fixme-all}
unset DISPLAY WAYLAND_DISPLAY
cd "$work/run"
status=0
timeout -k 5 300 "$WINE" ./save.exe "${arguments[@]}" </dev/null || status=$?
[[ $status == 0 ]] || echo "save-wine.sh: save.exe exited with status $status (1: unexpected result, 2: wrong DLL, 124: timeout)" >&2
exit "$status"
