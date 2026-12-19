#!/usr/bin/env bash
set -euo pipefail
[[ $# == 2 && $1 == /* && $2 == /* ]] || {
    echo 'usage: build-apps.sh ABSOLUTE_REACTOS_CACHE ABSOLUTE_WORKDIR' >&2
    exit 2
}
cache=$1
work=$2
mkdir -p "$work"
scratch=$(mktemp -d "$work/.apps.XXXXXXXX")
trap 'rm -rf "$scratch"' EXIT
export TMPDIR=$scratch ZIG_LOCAL_CACHE_DIR=$scratch/zig-local ZIG_GLOBAL_CACHE_DIR=$scratch/zig-global

here=$(cd -- "$(dirname -- "$0")" && pwd)
source=$cache/src
mine=$source/base/applications/games/winmine
clock=$source/modules/rostests/tests/capclock
sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
tools=$cache/tools/usr/bin/x86_64-w64-mingw32

# The application units are unmodified. WineMine's upstream non-__REACTOS__
# path does not use sound; its own Wine debug header disables release tracing.
cc=(clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector
    -fno-unwind-tables -fno-asynchronous-unwind-tables -O2 -ffunction-sections
    -fdata-sections -fms-extensions -fwrapv -D_WIN32_WINNT=0x0601 -DWINVER=0x0601
    -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any")
unicode=(-DUNICODE -D_UNICODE)
for unit in main dialog; do
    "${cc[@]}" "${unicode[@]}" -DWINE_NO_TRACE_MSGS -DWINE_NO_DEBUG_MSGS \
        -isystem "$source/sdk/include" -c "$mine/$unit.c" -o "$scratch/winmine-$unit.obj"
done
"${cc[@]}" "${unicode[@]}" -c "$here/app-start.c" -o "$scratch/winmine-start.obj"
"${cc[@]}" -c "$clock/capclock.c" -o "$scratch/capclock.obj"
"${cc[@]}" -c "$here/app-start.c" -o "$scratch/capclock-start.obj"

# Keep the original definitions and asset bytes apart from sound: the upstream
# no-sound build omits IDM_SOUND, so drop its menu item as well as the WAVs.
rc=("$tools-windres" --target=pe-x86-64 --preprocessor="$tools-gcc" -J rc -O res
    --preprocessor-arg=-E --preprocessor-arg=-xc-header --preprocessor-arg=-DRC_INVOKED
    -I "$sdk/x86_64-windows-gnu" -I "$sdk/any-windows-any" -I "$source/sdk/include"
    -I "$source/sdk/include/reactos" -I "$cache/out/sdk/include/reactos")
mkdir "$scratch/lang"
sed '/^IDW_.*[[:blank:]]WAVE[[:blank:]]/d' "$mine/rsrc.rc" > "$scratch/winmine.rc"
sed '/^[[:blank:]]*MENUITEM .*[,][[:blank:]]*IDM_SOUND$/d' "$mine/lang/en-US.rc" > "$scratch/lang/en-US.rc"
"${rc[@]}" -DLANGUAGE_EN_US -I "$mine" -i "$scratch/winmine.rc" -o "$scratch/winmine.res"
"${rc[@]}" -I "$clock" -i "$clock/capclock.rc" -o "$scratch/capclock.res"
mv -- "$scratch/"*.obj "$scratch/"*.res "$work/"
