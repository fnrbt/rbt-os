#!/usr/bin/env bash
# Optional: compare our d3dx9_34.dll with Wine's builtin one, on the synthetic input in wine.c.
#   cd user/win/d3dx9/v34/tests
#   WINE=/absolute/wine WINEPREFIX=/absolute/private/temporary/directory bash wine.sh
# WINEPREFIX must exist and be dedicated to tests. If it is empty, Wine initializes it. WINESERVER
# and the rest of the environment pass through, and the caller stops the server.
#
# RBTC is as in ../build.sh. Also needs x86_64-w64-mingw32-gcc with its d3dx9_34 import library.
set -euo pipefail
usage() { echo "wine.sh: $*" >&2; exit 2; }
[[ $# == 0 ]] || usage 'takes no arguments'
[[ ${WINE:-} == /* && -f $WINE && -x $WINE ]] || usage 'WINE must be the absolute path of an executable'
[[ ${WINEPREFIX:-} == /* && -d $WINEPREFIX ]] || usage 'WINEPREFIX must be an existing absolute directory'
[[ ! $WINEPREFIX -ef ${HOME:-}/.wine ]] || usage 'WINEPREFIX must not be the default prefix'
command -v x86_64-w64-mingw32-gcc >/dev/null || usage 'x86_64-w64-mingw32-gcc is not in PATH'
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# The program's directory has no d3dx9_34.dll. Ours is there under another name.
mkdir "$work/run"
bash "$here/../build.sh" "$work/built"
cp "$work/built/d3dx9_34.dll" "$work/run/rbt_d3dx9_34.dll"
x86_64-w64-mingw32-gcc -std=gnu17 -O2 -Wall -Wextra -Werror "$here/wine.c" -o "$work/run/compare.exe" -ld3dx9_34

# An asterisk extends an override to DLLs that are loaded by path. Without mscoree and mshtml, a
# new prefix does not offer to install Mono and Gecko.
export WINEDLLOVERRIDES='d3dx9_34,*d3dx9_34=b;rbt_d3dx9_34,*rbt_d3dx9_34=n;mscoree,mshtml='
export WINEDEBUG=${WINEDEBUG:-fixme-all}
cd "$work/run"
status=0
timeout -k 5 300 "$WINE" ./compare.exe </dev/null || status=$?
[[ $status == 0 ]] || echo "wine.sh: compare.exe exited with status $status (1: different, 2: wrong DLL, 124: timeout)" >&2
exit "$status"
