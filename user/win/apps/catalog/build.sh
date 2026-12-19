#!/usr/bin/env bash
set -euo pipefail
[[ $# == 2 && $1 == /* && $2 == /* ]] || { echo 'usage: build.sh ABSOLUTE_REACTOS_CACHE ABSOLUTE_OUTPUT' >&2; exit 2; }
cache=$1
out=$2
mkdir -p "$out"
work=$(mktemp -d "$out/.catalog.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
here=$(cd "$(dirname "$0")" && pwd)
src=$cache/src
ziglib=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')
sdk=$ziglib/libc/include
cc=(clang --target=x86_64-w64-windows-gnu -ffreestanding -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables -O2 -fms-extensions -fwrapv -DNDEBUG -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any")
"${cc[@]}" -fgnu89-inline -c "$here/strsafe.c" -o "$work/strsafe.obj"
for app in notepad charmap; do
    case $app in
        notepad) units=(dialog main printing settings text); rc=rsrc.rc;;
        charmap) units=(about charmap lrgcell map settings); rc=charmap.rc;;
    esac
    dir=$src/base/applications/$app
    objects=()
    for unit in "${units[@]}"; do
        "${cc[@]}" -c "$dir/$unit.c" -o "$work/$app-$unit.obj"
        objects+=("$work/$app-$unit.obj")
    done
    "${cc[@]}" -c "$here/start.c" -o "$work/$app-start.obj"
    tool=$cache/tools/usr/bin/x86_64-w64-mingw32
    "$tool-windres" --target=pe-x86-64 --preprocessor="$tool-gcc" -J rc -O res \
        --preprocessor-arg=-E --preprocessor-arg=-xc-header --preprocessor-arg=-DRC_INVOKED \
        -DUNICODE -D_UNICODE -DLANGUAGE_EN_US -I "$sdk/x86_64-windows-gnu" -I "$sdk/any-windows-any" \
        -I "$src/sdk/include" -I "$src/sdk/include/reactos" -I "$cache/out/sdk/include/reactos" \
        -I "$dir" -i "$dir/$rc" -o "$work/$app.res"
    for lib in comctl32 comdlg32 shell32; do
        llvm-dlltool -m i386:x86-64 -d "$ziglib/libc/mingw/lib-common/$lib.def" -l "$work/$lib.a"
    done
    printf 'LIBRARY getuname.dll\nEXPORTS\nGetUName\n' > "$work/getuname.def"
    llvm-dlltool -m i386:x86-64 -d "$work/getuname.def" -l "$work/getuname.a"
    libs=("$cache/out/win32ss/user/user32/CMakeFiles/libuser32.dir/libuser32.a"
          "$cache/out/win32ss/gdi/gdi32/CMakeFiles/libgdi32.dir/libgdi32.a"
          "$cache/out/dll/win32/advapi32/CMakeFiles/libadvapi32.dir/libadvapi32.a"
          "$cache/out/dll/win32/msvcrt/CMakeFiles/libmsvcrt.dir/libmsvcrt.a"
          "$cache/out/dll/win32/kernel32/CMakeFiles/libkernel32.dir/libkernel32.a"
          "$work/comctl32.a" "$work/comdlg32.a" "$work/shell32.a" "$work/getuname.a")
    libgcc=$("$tool-gcc" -print-libgcc-file-name)
    lld-link /machine:x64 /subsystem:windows /nodefaultlib /entry:CatalogStart /timestamp:0 \
        /out:"$out/$app.exe" "${objects[@]}" "$work/$app-start.obj" "$work/strsafe.obj" "$work/$app.res" "${libs[@]}" "$libgcc"
    PYTHONPATH="$cache/pefile.whl" python3 "$here/inventory.py" "$out/$app.exe" > "$out/$app.inventory.json"
done
