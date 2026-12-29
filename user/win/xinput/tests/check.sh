#!/usr/bin/env bash
# Check a build.sh output: the exports, the provider in FSI and as OS code, and a Win64
# game that runs the built DLL against the compiled provider under Wine.
# WINE names the Wine to use. WINEPREFIX defaults to a directory in the build output.
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: check.sh ABSOLUTE_BUILD_OUTPUT' >&2; exit 2; }
built=$1
[[ -f $built/xinput1_3.dll ]] || { echo "missing $built/xinput1_3.dll: run build.sh first" >&2; exit 2; }
cd "$(dirname "$0")"
rbtc=${RBTC:-$PWD/../../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
work=$(mktemp -d "$built/.check.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global

exports=$(llvm-readobj --coff-exports "$built/xinput1_3.dll" | sed -n 's/^ *Ordinal: //p; s/^ *Name: *//p' | paste -d' ' - - | grep ' .')
expected='2 XInputGetState
3 XInputSetState
4 XInputGetCapabilities
5 XInputEnable
8 XInputGetKeystroke'
[[ $exports == "$expected" ]] || { echo "xinput1_3.dll: unexpected exports: $exports" >&2; exit 1; }
imports=$(llvm-readobj --coff-imports "$built/xinput1_3.dll" | sed -n 's/^ *Name: //p')
[[ -z $imports ]] || { echo "xinput1_3.dll: unexpected imports: $imports" >&2; exit 1; }
echo 'PASS: exports and ordinals, no imports'

# These three are independent of each other and of the rest.
dotnet fsi --quiet --nologo provider.fsx & fsi=$!
"$rbtc" --shared --target x86_64-windows -o "$work/provider.dll" ../XInputProvider.fs ProviderHost.fs & provider=$!
"$rbtc" --run --entry probe ../XInputProvider.fs OsProbe.fs >"$work/os.log" 2>&1 & native=$!
trap 'wait; rm -rf "$work"' EXIT

sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -O1 -fms-extensions -std=c23 \
    -Wall -Wextra -Werror -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 \
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c game.c -o "$work/game.obj"
printf '%s\n' 'LIBRARY kernel32.dll' EXPORTS ExitProcess FreeLibrary GetModuleHandleA GetProcAddress GetStdHandle \
    LoadLibraryA VirtualProtect WriteFile >"$work/kernel32.def"
printf '%s\n' 'LIBRARY provider.dll' EXPORTS HostAttach HostDetach HostReport HostGrant HostRevoke HostFocus \
    HostRequest >"$work/provider.def"
for dll in kernel32 provider; do
    llvm-dlltool -m i386:x86-64 -D "$dll.dll" -d "$work/$dll.def" -l "$work/$dll.lib"
done
lld-link /machine:x64 /nodefaultlib /subsystem:console /entry:start /timestamp:0 /out:"$work/game.exe" \
    "$work/game.obj" "$work/kernel32.lib" "$work/provider.lib" "$built/xinput1_3.lib"
cp "$built/xinput1_3.dll" "$work/"
cp "$built/xinput1_3.dll" "$work/second.dll"

status=0
wait "$provider"
if wait "$native" && grep -qx 'result 0' "$work/os.log"; then echo 'PASS: provider as OS code'; else cat "$work/os.log" >&2; status=1; fi
wait "$fsi" || { echo 'FAIL: provider.fsx' >&2; status=1; }
if ! command -v "${WINE:-wine}" >/dev/null; then
    echo 'warning: Win64 game NOT RUN: it needs Wine (set WINE)' >&2
    exit $((status ? status : 77))
fi
# Wine has an xinput1_3.dll of its own. Only the native one may load.
export WINEPREFIX=${WINEPREFIX:-$built/wineprefix} WINEDEBUG=${WINEDEBUG:--all}
export WINEDLLOVERRIDES='xinput1_3=n;mscoree,mshtml='
(cd "$work" && timeout -s KILL 60 "${WINE:-wine}" ./game.exe) || { echo "FAIL: game.exe exited with $?" >&2; status=1; }
exit "$status"
