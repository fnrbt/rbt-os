#!/usr/bin/env bash
set -euo pipefail
[[ ${1:-} == /* && ( $# == 1 || ( $# == 2 && $2 == --apps ) ) ]] || { echo 'usage: build-client.sh ABSOLUTE_OUT [--apps]' >&2; exit 2; }
apps=${2:-}
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.win-client.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
upstream=$work/reactos
while read -r sha path; do
    bash ../nt/reactos-source.sh "$path" "$sha" "$upstream/$path"
done < reactos-sources.sha256

# Keep the syscall aliases in the limited export table identical to USER32's.
user32=$upstream/win32ss/user/user32
while IFS='=' read -r name entry; do
    grep -Eq "^@ stdcall $name\\([^)]*\\) $entry$" "$user32/user32.spec"
done < <(sed -n 's/^    \([^ ]*=[^ ]*\)$/\1/p' user32.def)

# The large Win32 modules depend on ReactOS process, GUI and IME internals.
# For those modules take exact leaves; SHA256 pins the source line ranges.
{
    echo '#include "user32.h"'
    if [[ -n $apps ]]; then
        # This profile validates the current process's registered callback.
        # RBT retires the faulting process rather than unwinding Windows SEH.
        echo 'BOOL NTAPI NtUserValidateTimerCallback(LPARAM callback);'
        echo '#undef _SEH2_TRY'
        echo '#undef _SEH2_EXCEPT'
        echo '#define _SEH2_TRY'
        echo '#define _SEH2_EXCEPT(filter) if (0)'
    else
        echo '#define NtUserValidateTimerCallback(callback) FALSE'
    fi
    sed -n '33,45p' "$user32/windows/defwnd.c"
    sed -n '34,105p;1987,2062p;2119,2143p;2324,2331p' "$user32/windows/message.c"
    sed -n '1471,1497p' "$user32/windows/class.c"
    sed -n '2539,2554p' "$upstream/win32ss/user/ntuser/painting.c"
} > "$work/leaves.c"

# Use Zig's MinGW headers only; neither Zig's compiler nor its CRT is linked.
sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
flags=(-ffreestanding -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables -O2)
roscc=(clang --target=x86_64-w64-windows-gnu "${flags[@]}" -ffunction-sections -fdata-sections)
rosincludes=(-fms-extensions -fwrapv -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601
             -I. -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any"
             -isystem "$upstream/sdk/include/reactos")
cc=(clang --target=x86_64-pc-windows-msvc "${flags[@]}" -Wall -Wextra -Werror)
link=(lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0)
profile=()
if [[ -n $apps ]]; then profile=(-DAPP_DESKTOP); fi
"${roscc[@]}" "${rosincludes[@]}" "${profile[@]}" -Wall -Wextra -Werror -c user32.c -o "$work/user32.obj"
# Compile draw.c and the same unmodified 32bpp DIB unit as the framebuf host
# proof. Prune definitions whose imports are unnecessary for this profile.
{
    echo '#include "win32k.h"'
    sed -n '79,97p' "$upstream/win32ss/gdi/ntgdi/rect.c"
} > "$work/rect.c"
for unit in draw leaves dib rect; do
    case $unit in
        draw)
            if [[ -n $apps ]]; then continue; fi
            source=$user32/windows/draw.c
            roots=FillRect ;;
        leaves)
            source=$work/leaves.c
            roots=DispatchMessageW,GetMessageW,PostQuitMessage
            if [[ -z $apps ]]; then roots+=,GetSysColorBrush,RegisterClassW,NtUserInvalidateRect; fi ;;
        dib)
            source=$upstream/win32ss/gdi/dib/dib32bppc.c
            roots=DIB_32BPP_ColorFill ;;
        rect)
            source=$work/rect.c
            roots=RECTL_vMakeWellOrdered ;;
    esac
    "${roscc[@]}" "${rosincludes[@]}" -I../nt/framebuf -emit-llvm -c "$source" -o "$work/$unit.bc"
    opt -passes=internalize,globaldce -internalize-public-api-list="$roots" "$work/$unit.bc" -o "$work/$unit-live.bc"
    "${roscc[@]}" -c "$work/$unit-live.bc" -o "$work/$unit.obj"
done
"${cc[@]}" "${profile[@]}" -c user32.S -o "$work/call.obj"
if [[ -n $apps ]]; then
    cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
    if [[ ! -f $cache/pefile.whl || ! -f $cache/out/sdk/include/reactos/buildno.h ]]; then
        bash ../nt/modules/build.sh "$cache"
    fi
    bash apps/build-apps.sh "$cache" "$work"
    bash apps/build-ft.sh "$cache" "$work"
    bash apps/build-glyph.sh "$cache" "$work"
    face=$cache/src/media/fonts/lucon.ttf
    echo "4b0f2e74055b214a8db781f04eb876f45336641ff1d320ee46b1d56f1ff48c0f  $face" | sha256sum -c -
    printf '.section .rdata,"dr"\n.globl ConsoleFace, ConsoleFaceEnd\nConsoleFace:\n.incbin "%s"\nConsoleFaceEnd:\n' "$face" |
        clang --target=x86_64-w64-windows-gnu -x assembler -c - -o "$work/app-face.obj"
    "${roscc[@]}" "${rosincludes[@]}" -D__REACTOS__ -isystem "$cache/src/sdk/lib/3rdparty/freetype/include" \
        -Wall -Wextra -Werror -c apps/font.c -o "$work/app-font.obj"
    awk '/^[[:space:]]*0x/ {
        if (n >= 32 && n < 127) { sub(/ *\/\/.*/, ""); gsub(/;/, ","); print "    {" $0 "}," }
        ++n
    } END { if (n != 128) exit 1 }' ../../os/font.fs > "$work/clock-font.inc"
    bash apps/calculator/build.sh "$cache" "$work"
    bash apps/calculator/crt.sh "$cache" "$work"
    bash apps/catalog/build.sh "$cache" "$work"
    bash apps/build-hive.sh "$cache" "$work"
    ZIG_GLOBAL_CACHE_DIR="$out/zig-cache" bash apps/independent/build.sh "$work/independent.exe"
    for unit in clock dib support memory controls dialog text storage clipboard runtime char notes; do
        "${roscc[@]}" "${rosincludes[@]}" -DAPP_DESKTOP -I"$work" -Wall -Wextra -Werror -c "apps/$unit.c" -o "$work/app-$unit.obj"
    done
    for unit in button static edit; do
        "${roscc[@]}" "${rosincludes[@]}" -Wall -Wextra -Werror -c "apps/upstream/$unit.c" -o "$work/app-upstream-$unit.obj"
    done
    # Build applications against the upstream SDK, never our projected exports.
    libraries=()
    for dll in user32 gdi32 kernel32 advapi32 msvcrt shell32; do
        case $dll in
            user32) dir=win32ss/user/user32 ;;
            gdi32) dir=win32ss/gdi/gdi32 ;;
            *) dir=dll/win32/$dll ;;
        esac
        llvm-dlltool -m i386:x86-64 -D "$dll.dll" -d "$cache/out/$dir/lib${dll}_implib.def" -l "$work/$dll.lib"
        libraries+=("$work/$dll.lib")
    done
    for name in winmine capclock; do
        lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0 \
            /entry:AppStart /out:"$work/$name.exe" "$work"/"$name"*.obj "$work/$name.res" "${libraries[@]}"
    done
    "${roscc[@]}" "${rosincludes[@]}" -c apps/file-probe.c -o "$work/file-probe.obj"
    "${link[@]}" /entry:AppStart /base:0x8001920000 /out:"$work/file-probe.exe" "$work/file-probe.obj" "$work/kernel32.lib"
    "${cc[@]}" -DAPP_DESKTOP -c ../nt/modules/start.c -o "$work/launch.obj"
    lld-link /machine:x64 /subsystem:native /nodefaultlib /fixed /nxcompat /timestamp:0 /base:0x8000000000 \
        /entry:Start /heap:131072,49152 /out:"$work/launch.exe" "$work/launch.obj" "$cache/ntdll.lib"
    # C_20127 occupies 17 pages at 0x8001e10000. Use the next 64 KiB boundary.
    "${link[@]}" /dll /noentry /base:0x8001e30000 /def:apps/user32.def /out:"$work/user32.dll" /implib:"$work/projection.lib" \
        "$work"/{user32,call,leaves,dib,rect}.obj "$work"/app-*.obj "$work/app-ft.lib" "$work/app-hive.lib" "$work/crt.lib" "$cache/ntdll.lib" "$work/kernel32.lib"
    cp "$cache/out/"{dll/ntdll/ntdll.dll,dll/ntdll/nt_0600/ntdll_vista.dll,dll/win32/kernel32/kernel32.dll} "$work/"
    clang -target x86_64-linux-gnu -c ../nt/modules/entry.S -o "$work/bridge.o"
    llvm-objcopy -O binary -j .text "$work/bridge.o" "$work/bridge.bin"
    packer=$PWD/apps/package.py
    export PYTHONPATH="$cache/pefile.whl:$PWD/../nt/modules"
    (cd "$work" && python3 -s -B "$packer" "$cache" winmine.exe:12 capclock.exe:0 independent.exe:0 calc-direct.exe:0 file-probe.exe:3 notepad.exe:3 charmap.exe:0)
    mv "$work"/{winmine,capclock,independent,calc-direct,file-probe,notepad,charmap}.{exe,pages} "$work"/{user32.dll,calc.exe} "$out/"
    exit 0
fi
"${link[@]}" /dll /noentry /base:0x8000010000 /def:user32.def /out:"$work/user32.dll" /implib:"$work/user32.lib" \
    "$work/user32.obj" "$work/call.obj" "$work/draw.obj" "$work/leaves.obj" "$work/dib.obj" "$work/rect.obj"
"${cc[@]}" -c client.c -o "$work/client.obj"
"${link[@]}" /entry:ClientMain /base:0x8000000000 /out:"$work/client.exe" "$work/client.obj" "$work/user32.lib"
mv "$work/client.exe" "$work/user32.dll" "$out/"
