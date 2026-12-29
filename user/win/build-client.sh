#!/usr/bin/env bash
set -euo pipefail
[[ ${1:-} == /* && ( $# == 1 || ( $# == 2 && $2 =~ ^--(apps|d3d9|d3d9-engine|d3d11|vertices)$ ) ) ]] ||
    { echo 'usage: build-client.sh ABSOLUTE_OUT [--apps | --d3d9 | --d3d9-engine | --d3d11 | --vertices]' >&2; exit 2; }
# RBTC overrides the F# compiler: a command name, or a path from the caller's directory.
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
apps=
d3d=
engine=
profile=()
units=(draw leaves dib rect)
exports=(/export:FillRect)
case ${2:-} in
    --apps) apps=1; profile=(-DAPP_DESKTOP); units=(leaves dib rect) ;;
    --d3d9-engine) engine=1 ;;
    # APP_D3D9 selects USER32's GPU submission projection, common to both APIs.
    --d3d9|--d3d11|--vertices)
        d3d=${2#--}
        profile=(-DAPP_D3D9)
        units=(leaves)
        exports=(/export:IsWindow /export:RbtSubmitGpu)
        if [[ $d3d == vertices ]]; then
            # What Microsoft's sample imports beyond user32.def.
            exports+=(/export:PeekMessageW /export:RegisterClassExW /export:ShowWindow
                      /export:TranslateMessage /export:UnregisterClassW /export:UpdateWindow)
        fi ;;
esac
out=$1
mkdir -p "$out"
work=$(mktemp -d "$out/.win-client.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work ZIG_LOCAL_CACHE_DIR=$work/zig-local ZIG_GLOBAL_CACHE_DIR=$work/zig-global
cd "$(dirname "$0")"
upstream=$work/reactos

# Use Zig's MinGW headers only; neither Zig's compiler nor its CRT is linked.
sdk=$(zig env | python3 -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
flags=(-ffreestanding -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables -O2)
roscc=(clang --target=x86_64-w64-windows-gnu "${flags[@]}" -ffunction-sections -fdata-sections)
rosincludes=(-fms-extensions -fwrapv -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601
             -I. -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any"
             -isystem "$upstream/sdk/include/reactos")
cc=(clang --target=x86_64-pc-windows-msvc "${flags[@]}" -Wall -Wextra -Werror)
link=(lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0)

# The full Direct3D 9 engine for an NT guest that has the real system DLLs. It is
# relocatable and links upstream import libraries, never our projected USER32.
if [[ -n $engine ]]; then
    rbtc=${rbtc:-$PWD/../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
    units=(d3d9 programs engine textures rbt_submit_desktop)
    # Compilation order.
    modules=(../../../rbt-gpu/src/Core/BlockCompression.fs d3d9/{D3d9,Programs,Textures,Engine}.fs)
    for source in "${units[@]/#/d3d9/}"; do
        [[ -f $source.c ]] || { echo "build-client.sh: missing user/win/$source.c" >&2; exit 1; }
    done
    for source in "${modules[@]}" d3d9/texture-commands.fsx; do
        [[ -f $source ]] || { echo "build-client.sh: missing user/win/$source" >&2; exit 1; }
    done

    cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
    # NTDLL also exports the memory helpers that Clang may call.
    defs=("$cache/out/"{dll/win32/kernel32/libkernel32,win32ss/user/user32/libuser32,dll/ntdll/libntdll}_implib.def)
    # These files are all this profile needs from a ReactOS build.
    for def in "${defs[@]}"; do
        if [[ ! -f $def ]]; then
            bash ../nt/modules/build.sh "$cache"
            break
        fi
    done

    enginecc=("${roscc[@]}" "${rosincludes[@]}" -isystem "$cache/src/sdk/include/reactos" -I"$work"
              -std=c23 -Wall -Wextra -Werror)
    # The native test's window and monitor size. Only native.sh compiles with d3dcc
    # in this profile, so these never reach the objects or programs of a guest.
    if [[ ${D3D9_NATIVE_TEST:-} == 1 ]]; then
        native_width=${D3D9_NATIVE_WIDTH:-320}
        native_height=${D3D9_NATIVE_HEIGHT:-200}
        # Match the digits first: shell arithmetic would evaluate anything else.
        [[ $native_width =~ ^[1-9][0-9]{0,3}$ && $native_width -le 1600 ]] ||
            { echo 'build-client.sh: D3D9_NATIVE_WIDTH must be a decimal integer from 1 to 1600' >&2; exit 2; }
        [[ $native_height =~ ^[1-9][0-9]{0,2}$ && $native_height -le 900 ]] ||
            { echo 'build-client.sh: D3D9_NATIVE_HEIGHT must be a decimal integer from 1 to 900' >&2; exit 2; }
        d3dcc=("${enginecc[@]}" "-DNATIVE_WIDTH=$native_width" "-DNATIVE_HEIGHT=$native_height")
    fi
    # Only the native test may reuse objects that D3D9_NATIVE_OBJECT_DIR kept. That
    # path exits before anything is linked for a guest.
    object_dir=$work
    reuse=
    if [[ ${D3D9_NATIVE_TEST:-} == 1 && -n ${D3D9_NATIVE_REUSE_DIR:-} ]]; then
        [[ $D3D9_NATIVE_REUSE_DIR == /* ]] ||
            { echo 'build-client.sh: D3D9_NATIVE_REUSE_DIR must be an absolute path' >&2; exit 2; }
        object_dir=$D3D9_NATIVE_REUSE_DIR
        reuse=1
    fi
    # The native test replaces only the system call object, so keep it separate.
    submit_object=$work/engine-rbt_submit_desktop.obj
    engine_objects=("$object_dir"/engine-{fs,d3d9,programs,engine,textures}.obj)
    if [[ -n $reuse ]]; then
        for object in "${engine_objects[@]}"; do
            [[ -f $object ]] || { echo "build-client.sh: missing $object" >&2; exit 1; }
        done
        source d3d9/tests/native.sh
        exit 0
    fi

    # Further guest programs, one per d3d9/tests/NAME.c. A native run of some other
    # source needs none of them, and must work while they are being written.
    fixtures=(multipass hdr mrt coverage texel-centres fixed-transform)
    if [[ ${D3D9_NATIVE_TEST:-} == 1 && -n ${D3D9_NATIVE_SOURCE:-} ]]; then fixtures=(); fi
    for fixture in "${fixtures[@]}"; do
        [[ -f d3d9/tests/$fixture.c ]] ||
            { echo "build-client.sh: missing user/win/d3d9/tests/$fixture.c" >&2; exit 1; }
    done

    libraries=()
    for def in "${defs[@]}"; do
        dll=${def##*/lib}
        dll=${dll%_implib.def}
        llvm-dlltool -m i386:x86-64 -D "$dll.dll" -d "$def" -l "$work/$dll.lib"
        libraries+=("$work/$dll.lib")
    done

    # Only the compact DLL uses generate.fsx's templates; Engine.fs encodes its own commands.
    dotnet fsi --quiet --nologo d3d9/texture-commands.fsx "$work/texture-commands.inc"
    if [[ -f d3d9/engine-commands.fsx ]]; then
        dotnet fsi --quiet --nologo d3d9/engine-commands.fsx "$work/engine-commands.inc"
    fi

    for unit in "${units[@]}"; do
        "${enginecc[@]}" -DD3D9_ENGINE -c "d3d9/$unit.c" -o "$work/engine-$unit.obj"
    done
    "$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/engine-fs.obj" "${modules[@]}"
    # Diagnostic guest programs only: hold each presented frame until Space is pressed.
    pipeline_flags=()
    if [[ ${D3D9_PIPELINE_KEY_ADVANCE:-} == 1 ]]; then pipeline_flags=(-DPIPELINE_KEY_ADVANCE); fi
    "${enginecc[@]}" "${pipeline_flags[@]}" -c d3d9/tests/pipeline.c -o "$work/pipeline.obj"
    # The other fixtures have only PipelineTest; guest.h supplies the program around it.
    for fixture in "${fixtures[@]}"; do
        "${enginecc[@]}" "${pipeline_flags[@]}" -DFIXTURE_GUEST -include d3d9/tests/guest.h \
            -c "d3d9/tests/$fixture.c" -o "$work/$fixture.obj"
    done

    link=(lld-link /machine:x64 /subsystem:windows /nodefaultlib /dynamicbase /nxcompat /timestamp:0)
    "${link[@]}" /dll /noentry /base:0x180000000 /def:d3d9/d3d9.def /out:"$work/d3d9.dll" \
        /implib:"$work/d3d9.lib" "${engine_objects[@]}" "$submit_object" "${libraries[@]}"
    programs=()
    for program in pipeline "${fixtures[@]}"; do
        "${link[@]}" /entry:PipelineMain /out:"$work/$program.exe" "$work/$program.obj" "$work/d3d9.lib" "${libraries[@]}"
        programs+=("$work/$program.exe")
    done
    if [[ ${D3D9_NATIVE_TEST:-} == 1 ]]; then
        # Keep the engine objects for consumer tests to link; $work is temporary.
        if [[ -n ${D3D9_NATIVE_OBJECT_DIR:-} ]]; then
            [[ $D3D9_NATIVE_OBJECT_DIR == /* ]] ||
                { echo 'build-client.sh: D3D9_NATIVE_OBJECT_DIR must be an absolute path' >&2; exit 2; }
            mkdir -p "$D3D9_NATIVE_OBJECT_DIR"
            cp "${engine_objects[@]}" "$D3D9_NATIVE_OBJECT_DIR/"
        fi
        source d3d9/tests/native.sh
    fi
    mv "$work/d3d9.dll" "${programs[@]}" "$out/"
    exit 0
fi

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

"${roscc[@]}" "${rosincludes[@]}" "${profile[@]}" -Wall -Wextra -Werror -c user32.c -o "$work/user32.obj"
# Compile draw.c and the same unmodified 32bpp DIB unit as the framebuf host
# proof. Prune definitions whose imports are unnecessary for this profile.
{
    echo '#include "win32k.h"'
    sed -n '79,97p' "$upstream/win32ss/gdi/ntgdi/rect.c"
} > "$work/rect.c"
objects=()
for unit in "${units[@]}"; do
    case $unit in
        draw)
            source=$user32/windows/draw.c
            roots=FillRect ;;
        leaves)
            source=$work/leaves.c
            roots=DispatchMessageW,GetMessageW,PostQuitMessage
            if [[ -z $apps ]]; then roots+=,RegisterClassW,NtUserInvalidateRect; fi
            if [[ -z ${2:-} ]]; then roots+=,GetSysColorBrush; fi ;;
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
    objects+=("$work/$unit.obj")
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
    } END { if (n != 128) exit 1 }' ../../lib/graphics/font.fs > "$work/clock-font.inc"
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
        "$work"/{user32,call}.obj "${objects[@]}" "$work"/app-*.obj "$work/app-ft.lib" "$work/app-hive.lib" "$work/crt.lib" "$cache/ntdll.lib" "$work/kernel32.lib"
    cp "$cache/out/"{dll/ntdll/ntdll.dll,dll/ntdll/nt_0600/ntdll_vista.dll,dll/win32/kernel32/kernel32.dll} "$work/"
    clang -target x86_64-linux-gnu -c ../nt/modules/entry.S -o "$work/bridge.o"
    llvm-objcopy -O binary -j .text "$work/bridge.o" "$work/bridge.bin"
    packer=$PWD/apps/package.py
    export PYTHONPATH="$cache/pefile.whl:$PWD/../nt/modules"
    (cd "$work" && python3 -s -B "$packer" "$cache" winmine.exe:12 capclock.exe:0 independent.exe:0 calc-direct.exe:0 file-probe.exe:3 notepad.exe:3 charmap.exe:0)
    mv "$work"/{winmine,capclock,independent,calc-direct,file-probe,notepad,charmap}.{exe,pages} "$work"/{user32.dll,calc.exe} "$out/"
    exit 0
fi
"${link[@]}" /dll /noentry /base:0x8000010000 /def:user32.def "${exports[@]}" /out:"$work/user32.dll" /implib:"$work/user32.lib" \
    "$work/user32.obj" "$work/call.obj" "${objects[@]}"
libraries=("$work/user32.lib")
outputs=("$work/client.exe" "$work/user32.dll")
if [[ -n $d3d ]]; then
    rbtc=${rbtc:-$PWD/../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
    d3dcc=("${roscc[@]}" "${rosincludes[@]}" -I"$work" -std=c23 -Wall -Wextra -Werror)

    # d3d_dll NAME BASE GLUE.c LIBRARY MODULE.fs...
    # C holds only the COM ABI and data layout; F# is the implementation. The
    # modules live beside GLUE.c and are listed in compilation order.
    d3d_dll() {
        local name=$1 base=$2 glue=$3 library=$4 part
        shift 4
        local dir=${glue%/*}
        local sources=("${@/#/$dir/}")
        for part in "${sources[@]}"; do
            [[ -f $part ]] || { echo "build-client.sh: missing user/win/$part" >&2; return 1; }
        done
        if [[ -f $dir/generate.fsx ]]; then
            dotnet fsi --quiet --nologo "$dir/generate.fsx" "$work/$name-commands.inc"
        fi
        "${d3dcc[@]}" -c "$glue" -o "$work/$name-abi.obj"
        "$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/$name-fs.obj" "${sources[@]}"
        # The loader admits no exception directory, and nothing here unwinds.
        for part in abi fs; do
            llvm-objcopy --remove-section=.pdata --remove-section=.xdata "$work/$name-$part.obj"
        done
        "${link[@]}" /dll /noentry /base:"$base" /def:"$dir/$name.def" /out:"$work/$name.dll" \
            /implib:"$work/$name.lib" "$work/$name-abi.obj" "$work/$name-fs.obj" "$library"
        libraries+=("$work/$name.lib")
        outputs+=("$work/$name.dll")
    }

    if [[ $d3d != d3d11 ]]; then
        d3d_dll d3d9 0x8000e00000 d3d9/d3d9.c "$work/user32.lib" D3d9.fs
    else
        d3d_dll d3d11 0x8000e00000 d3d11/abi.c "$work/user32.lib" \
            D3dMemory.fs D3dStream.fs D3dObjects.fs D3dShader.fs D3dContext.fs D3dDevice.fs D3d11.fs
        d3d_dll dxgi 0x8000e80000 dxgi/abi.c "$work/d3d11.lib" Dxgi.fs
        # The demo ships unmodified FXC output, as an SDK application would.
        python3 - ../../../rbt-gpu/tests/DxbcFixtures.fsx "$work/d3d11-shaders.inc" <<'EOF'
import base64, re, struct, sys

source = open(sys.argv[1], encoding='utf-8').read()
with open(sys.argv[2], 'w', encoding='ascii') as out:
    for name in ('colorVertex', 'colorPixel'):
        found = re.findall(rf'^let {name} = Convert\.FromBase64String "([A-Za-z0-9+/=]+)"\s*$', source, re.M)
        if len(found) != 1:
            sys.exit(f'{sys.argv[1]}: expected one {name} fixture')
        blob = base64.b64decode(found[0], validate=True)
        if len(blob) < 32 or blob[:4] != b'DXBC' or struct.unpack_from('<I', blob, 24)[0] != len(blob):
            sys.exit(f'{sys.argv[1]}: {name} is not a complete DXBC container')
        print(f'static const BYTE {name}[] = {{{",".join(map(str, blob))}}};', file=out)
EOF
    fi
    if [[ $d3d == vertices ]]; then
        source d3d9/tests/vertices.sh
    else
        "${d3dcc[@]}" -c "$d3d/demo.c" -o "$work/client.obj"
    fi
else
    "${cc[@]}" -c client.c -o "$work/client.obj"
fi
"${link[@]}" /entry:ClientMain /base:0x8000000000 /out:"$work/client.exe" "$work/client.obj" "${libraries[@]}"
mv "${outputs[@]}" "$out/"
