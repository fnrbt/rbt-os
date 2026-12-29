#!/usr/bin/env bash
# Optional: inspect the d3dx9_34.dll of build.sh's --compile, and compare its D3DXCompileShader with that
# of Wine's builtin one, on the synthetic input in compile.c.
#   cd user/win/d3dx9/v34/tests
#   VKD3D_ARCHIVE=/absolute/vkd3d-2.2.tar.xz VKD3D_SPIRV_INCLUDE=/absolute/headers/usr/include \
#   WINE=/absolute/wine WINEPREFIX=/absolute/private/temporary/directory bash compile-wine.sh
# WINEPREFIX must exist and be dedicated to tests. If it is empty, Wine initializes it. WINESERVER
# and the rest of the environment pass through, and the caller stops the server.
# Nothing is downloaded, and without D3DX_TEXTURES=1 Wine gets no display.
#
# D3DX_TEXTURES=1 then also draws with shaders that our DLL compiled, on a real Direct3D 9 device, with
# compile-device.c. That needs a DISPLAY with OpenGL, which may be a private Xvfb with llvmpipe. The
# comparison gets it too, as both programs share a Wine desktop. The window is hidden and the display mode
# is not changed. Without such a display this fails; it is not skipped.
#
# RBTC is as in ../build.sh. Also needs binutils' objdump with pei-x86-64 support, and
# x86_64-w64-mingw32-gcc with its d3dx9_34 import library, and for D3DX_TEXTURES=1 that of d3d9.
set -euo pipefail
usage() { echo "compile-wine.sh: $*" >&2; exit 2; }
fail() { echo "compile-wine.sh: $*" >&2; exit 1; }
[[ $# == 0 ]] || usage 'takes no arguments'
[[ ${VKD3D_ARCHIVE:-} == /* && -f $VKD3D_ARCHIVE ]] || usage 'VKD3D_ARCHIVE must be the absolute path of a file'
[[ ${VKD3D_SPIRV_INCLUDE:-} == /* && -d $VKD3D_SPIRV_INCLUDE ]] ||
    usage 'VKD3D_SPIRV_INCLUDE must be an existing absolute directory'
[[ ${WINE:-} == /* && -f $WINE && -x $WINE ]] || usage 'WINE must be the absolute path of an executable'
[[ ${WINEPREFIX:-} == /* && -d $WINEPREFIX ]] || usage 'WINEPREFIX must be an existing absolute directory'
[[ ! $WINEPREFIX -ef ${HOME:-}/.wine ]] || usage 'WINEPREFIX must not be the default prefix'
textures=${D3DX_TEXTURES:-0}
[[ $textures == [01] ]] || usage 'D3DX_TEXTURES must be 0 or 1'
[[ $textures == 0 || -n ${DISPLAY:-} ]] || usage 'D3DX_TEXTURES=1 needs a DISPLAY with OpenGL'
for tool in objdump x86_64-w64-mingw32-gcc; do
    command -v "$tool" >/dev/null || usage "$tool is not in PATH"
done
export VKD3D_ARCHIVE VKD3D_SPIRV_INCLUDE WINEPREFIX
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# The program's directory has no d3dx9_34.dll. Ours is there under another name.
mkdir "$work/run"
bash "$here/../build.sh" "$work/built" --compile
cp "$work/built/d3dx9_34.dll" "$work/run/rbt_d3dx9_34.dll"

# --- the built library ------------------------------------------------------------

LC_ALL=C objdump -p "$work/built/d3dx9_34.dll" >"$work/dll.txt"

# The default build's exports and one more. As in check.sh, the number of addresses comes first, as an
# export without a name is only in that table.
expected=$({ awk 'names && NF { print $1 } /^EXPORTS/ { names = 1 }' "$here/../d3dx9_34.def"
             echo D3DXCompileShader; } | LC_ALL=C sort | xargs)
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
[[ $exports == "15 $expected" ]] || fail "unexpected exports: $exports"

# A line for each imported DLL, and one for each function with its DLL. Repeated ones are kept, and an import
# by ordinal has <none> for a name, so both are differences. As in check.sh, rows of an import table start
# with the address of the name.
kernel32='CloseHandle CreateFileA GetCurrentThreadId GetLastError GetProcessHeap HeapAlloc HeapFree WriteFile'
msvcrt='__iob_func __setusermatherr _errno _fileno _fstat64 _vscprintf _vsnprintf atoi bsearch calloc clearerr'
msvcrt+=' exit fclose feof ferror fopen fprintf fread free fwrite getc isprint isspace malloc memchr memcmp'
msvcrt+=' memcpy memmove memset qsort realloc sprintf sscanf strcmp strcpy strlen strncmp strrchr strstr strtod'
msvcrt+=' strtoul vfprintf'
{
    echo kernel32.dll
    printf 'kernel32.dll %s\n' $kernel32
    echo msvcrt.dll
    printf 'msvcrt.dll %s\n' $msvcrt
} | LC_ALL=C sort >"$work/imports-expected.txt"
awk '
    /DLL Name:/ { dll = tolower($NF); print dll; table = 1; next }
    !NF { table = 0 }
    table && $1 ~ /^[0-9a-f]+$/ { print dll, $NF }
' "$work/dll.txt" | LC_ALL=C sort >"$work/imports.txt"
diff "$work/imports-expected.txt" "$work/imports.txt" >&2 || fail 'unexpected imports (<: missing, >: extra)'

# There must be no entry point, and data directories 9 (TLS) and d (delayed imports) must be empty. All
# three lines must be there, so that another output format is not taken for success.
headers=$(awk '
    $1 == "AddressOfEntryPoint" { print "entry", ($2 ~ /^0+$/ ? "none" : $2) }
    $1 == "Entry" && $2 == "9" { print "tls", ($3 $4 ~ /^0+$/ ? "none" : $3) }
    $1 == "Entry" && $2 == "d" { print "delay", ($3 $4 ~ /^0+$/ ? "none" : $3) }
' "$work/dll.txt" | xargs)
[[ $headers == 'entry none tls none delay none' ]] || fail "unexpected entry point, TLS or delayed imports: $headers"

# --- behavior -------------------------------------------------------------------

x86_64-w64-mingw32-gcc -std=gnu17 -O2 -Wall -Wextra -Werror "$here/compile.c" \
    -o "$work/run/compile.exe" -ld3dx9_34

# As in wine.sh. Wine's d3dx9_34 compiles with d3dcompiler_47, which must be the builtin one too.
export WINEDLLOVERRIDES='d3dx9_34,*d3dx9_34,d3dcompiler_47,*d3dcompiler_47=b;rbt_d3dx9_34,*rbt_d3dx9_34=n;mscoree,mshtml='
export WINEDEBUG=${WINEDEBUG:-fixme-all}
# The first program starts the prefix's desktop. If that has no display, compile-device.exe cannot create its
# window later, even with DISPLAY set. So the display is only removed when nothing is drawn.
[[ $textures == 1 ]] || unset DISPLAY WAYLAND_DISPLAY
cd "$work/run"
status=0
timeout -k 5 300 "$WINE" ./compile.exe </dev/null || status=$?
[[ $status == 0 ]] || echo "compile-wine.sh: compile.exe exited with status $status (124: timeout)" >&2
[[ $status == 0 && $textures == 1 ]] || exit "$status"

# --- drawing --------------------------------------------------------------------

# This program imports our DLL by its real name, from its own directory, and Wine may not replace it with
# the builtin one.
x86_64-w64-mingw32-gcc -std=gnu17 -O2 -Wall -Wextra -Werror "$here/compile-device.c" \
    -o "$work/built/compile-device.exe" "$work/built/d3dx9_34.lib" -ld3d9
export WINEDLLOVERRIDES='d3dx9_34,*d3dx9_34=n;d3d9,*d3d9=b;mscoree,mshtml='
cd "$work/built"
timeout -k 5 300 "$WINE" ./compile-device.exe </dev/null || status=$?
[[ $status == 0 ]] ||
    echo "compile-wine.sh: compile-device.exe exited with status $status (1: wrong pixel or no device, 124: timeout)" >&2
exit "$status"
