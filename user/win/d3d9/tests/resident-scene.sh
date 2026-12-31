#!/usr/bin/env bash
# Run one build of resident-scene.c under Wine twice: with Wine's builtin d3d9.dll on Mesa's
# software OpenGL, and with the desktop (D3D9_ENGINE) build of ours. As in blit.sh, ours has
# blit-submit.c in place of rbt_submit_desktop.c; resident-scene-replay.fsx executes its
# frames on the software renderer and checks each presented image against the reference.
#   WINE=/absolute/wine WINEPREFIX=/absolute/private/directory \
#       xvfb-run -a bash resident-scene.sh /absolute/new/directory \
#           [--hazards | --clears | --reset | --timing /absolute/guest.exe]
# --hazards runs resident-scene-hazards.c instead, and --clears resident-scene-clears.c, with
# the same checks as the default. --reset, also with those checks, runs the SCENE_RESET build
# of resident-scene-hazards.c: a Reset is refused while DEFAULT geometry is held, then succeeds
# once it is released, and the same device draws a fresh mesh cold and then warm. Its three
# different images are read back before each Present.
# --timing checks the 9 unkeyed frames instead. Ours then runs an exact copy of guest.exe, an
# already built SCENE_TIMING guest. As that reads back only its first frame, the reference is
# the same source linked with scripts/d3d_apps/reference.c, which saves every presented image.
# WINEPREFIX must exist and be dedicated to tests. The caller supplies DISPLAY, with OpenGL
# for the builtin DLL, and stops the Wine server.
#
# The output directory must not exist. It keeps the programs, logs and captures:
#   reference/  0.bgra 1.bgra 2.bgra, the same as PNG, wine.log, evidence.txt
#   engine/     0.bgra 1.bgra 2.bgra, d3d9.dll, replay.log, present-0.bgra to present-2.bgra
# With --timing, reference/ has 0.bgra to 8.bgra and index.tsv, and engine/ has only the
# present-0.bgra to present-8.bgra of the replay. RESIDENT_TRACE=1 adds
# engine/resident-trace.tsv and engine/frames.bin, which resident-scene-replay.fsx describes.
#
# RBTC overrides the F# compiler: a command name or a path. RBT_GPU, an absolute path,
# overrides the rbt-gpu checkout beside this repository. D3D9_SOURCE, an absolute path,
# overrides the DLL's source, user/win/d3d9; the rest of its tree, such as an extracted
# git archive, must be around it. The fixture always comes from beside this script.
# Also needs clang, lld-link, dotnet, python3 with PIL, and x86_64-w64-mingw32-gcc with its
# d3d9 import library.
set -euo pipefail
usage() { echo "resident-scene.sh: $*" >&2; exit 2; }
fail() { echo "resident-scene.sh: $*" >&2; exit 1; }
[[ ${1:-} == /* && ( $# == 1 || ( $# == 2 && ( $2 == --hazards || $2 == --clears || $2 == --reset ) ) ||
    ( $# == 3 && $2 == --timing && $3 == /* ) ) ]] ||
    usage 'takes the absolute path of a new output directory, then optionally --hazards, --clears, --reset or --timing ABSOLUTE_GUEST_EXE'
out=$1
fixture=resident-scene.c
[[ ${2:-} != --hazards && ${2:-} != --reset ]] || fixture=resident-scene-hazards.c
[[ ${2:-} != --clears ]] || fixture=resident-scene-clears.c
guest=${3:-}
frames=3
[[ -z $guest ]] || frames=9
[[ -z $guest || -f $guest ]] || usage "$guest is not a file"
[[ ! -e $out && ! -L $out ]] || usage "$out already exists"
[[ ${WINE:-} == /* && -f $WINE && -x $WINE ]] || usage 'WINE must be the absolute path of an executable'
[[ ${WINEPREFIX:-} == /* && -d $WINEPREFIX ]] || usage 'WINEPREFIX must be an existing absolute directory'
[[ ! $WINEPREFIX -ef ${HOME:-}/.wine ]] || usage 'WINEPREFIX must not be the default prefix'
[[ -n ${DISPLAY:-} ]] || usage 'DISPLAY is not set'
here=$(cd "$(dirname "$0")" && pwd)
[[ -f $here/$fixture ]] || usage "$here/$fixture is missing"
root=$(cd "$here/../../../.." && pwd)
d3d9=${D3D9_SOURCE:-$(dirname "$here")}
[[ $d3d9 == /* && -f $d3d9/d3d9.c && -f $d3d9/../win_protocol.h && -f $root/services/graphics/DirectDxbc.fs ]] ||
    usage "D3D9_SOURCE must be an absolute user/win/d3d9 in its source tree, not $d3d9"
gpu=${RBT_GPU:-$root/../rbt-gpu}
[[ $gpu == /* && -f $gpu/src/Render/Service.fs ]] || usage "RBT_GPU must be an absolute rbt-gpu checkout, not $gpu"
rbtc=${RBTC:-$root/../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
for tool in "$rbtc" clang lld-link dotnet python3 x86_64-w64-mingw32-gcc; do
    command -v "$tool" >/dev/null || usage "$tool is not available"
done
python3 -c 'from PIL import Image' || usage 'python3 has no PIL'
wrapper=$root/scripts/d3d_apps/reference.c
[[ -z $guest || -f $wrapper ]] || usage "$wrapper is missing"
declare -A library
for dll in d3d9 kernel32 user32 ntdll ${guest:+msvcrt}; do
    library[$dll]=$(x86_64-w64-mingw32-gcc -print-file-name="lib$dll.a")
    [[ -f ${library[$dll]} ]] || usage "MinGW-w64 has no lib$dll.a"
done
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir -p "$(dirname "$out")"
mkdir "$out" "$out/reference" "$out/engine"

# The scripts load rbt-gpu by relative path, so copy them to a tree where it is a sibling.
stage=$work/tree/rbt-os/user
mkdir -p "$stage/win/d3d9/tests" "$work/tree/rbt-os/services/graphics"
ln -s "$gpu" "$work/tree/rbt-gpu"
cp "$d3d9/texture-commands.fsx" "$stage/win/d3d9/"
cp "$here/resident-scene-replay.fsx" "$stage/win/d3d9/tests/"
cp "$root/services/graphics/DirectDxbc.fs" "$work/tree/rbt-os/services/graphics/"

# As build-client.sh --d3d9-engine, but with the system's MinGW-w64 headers and import libraries.
cc=(clang --target=x86_64-w64-windows-gnu -std=gnu2x -Wall -Wextra -Werror -O2 -ffreestanding -fms-extensions
    -fwrapv -fno-stack-protector -fno-unwind-tables -fno-asynchronous-unwind-tables
    -DUNICODE -D_UNICODE -D_WIN32_WINNT=0x0601 -DWINVER=0x0601)
link=(lld-link /machine:x64 /nodefaultlib /dynamicbase /nxcompat /timestamp:0)

scene=(-DSCENE_CAPTURE)
[[ ${2:-} != --reset ]] || scene+=(-DSCENE_RESET)
inputs=("$work/resident-scene.obj" "${library[d3d9]}" "${library[kernel32]}" "${library[user32]}")
if [[ -n $guest ]]; then
    scene=(-DSCENE_TIMING -DDirect3DCreate9=ReferenceCreate9)
    "${cc[@]}" -c "$wrapper" -o "$work/reference.obj"
    inputs+=("$work/reference.obj" "${library[msvcrt]}")
fi
"${cc[@]}" -DFIXTURE_GUEST -include "$here/guest.h" "${scene[@]}" \
    -c "$here/$fixture" -o "$work/resident-scene.obj"
"${link[@]}" /subsystem:console /entry:PipelineMain /out:"$out/reference/resident-scene.exe" "${inputs[@]}"
cp "${guest:-$out/reference/resident-scene.exe}" "$out/engine/resident-scene.exe"

dotnet fsi --quiet --nologo "$stage/win/d3d9/texture-commands.fsx" "$work/texture-commands.inc"
# The test transport comes from the DLL's tree, as a baseline snapshot has its own frozen copy.
# D3D9_TRACE_ASYNC makes newer versions report the async bit in the readback length to the
# replay script; older versions ignore it.
objects=()
for source in "$d3d9"/{d3d9,programs,engine,textures}.c "$d3d9/tests/blit-submit.c"; do
    object=$work/$(basename "$source" .c).obj
    "${cc[@]}" -DD3D9_ENGINE -DD3D9_TRACE_ASYNC -I"$work" -c "$source" -o "$object"
    objects+=("$object")
done
TMPDIR=$work "$rbtc" --shared --no-heap --target x86_64-windows --emit-obj -o "$work/fs.obj" \
    "$gpu/src/Core/BlockCompression.fs" "$d3d9"/{D3d9,Programs,Textures,Engine}.fs
"${link[@]}" /dll /noentry /subsystem:windows /base:0x180000000 /def:"$d3d9/d3d9.def" \
    /out:"$out/engine/d3d9.dll" /implib:"$work/d3d9.lib" "${objects[@]}" "$work/fs.obj" \
    "${library[kernel32]}" "${library[user32]}" "${library[ntdll]}"

# Inherited settings that could inject code, or change the renderer or display.
unset LD_PRELOAD WINEDLLPATH WINEARCH WINE_D3D_CONFIG WAYLAND_DISPLAY

# run NAME LOG COMMAND...: run in the output directory NAME, with all output in its file LOG.
# The program exits with the source line that failed, but Wine keeps only the low 8 bits.
run() {
    local name=$1 log=$out/$1/$2 status=0 code
    shift 2
    (cd "$out/$name" && exec timeout -k 5 90 "$@") </dev/null >"$log" 2>&1 || status=$?
    [[ $status != 0 ]] || return 0
    tail -n 20 "$log" >&2
    code=$status
    # The replay fails with its own status, and reports the program's.
    if [[ $name == engine ]]; then
        code=$(sed -nE 's/.*exited with status ([0-9]+).*/\1/p' "$log" | tail -n 1)
    fi
    if [[ -n $code && $status != 124 && $status != 137 ]]; then
        echo "resident-scene.sh: if the program exited with $code, the failed line is one of:" >&2
        awk -v code="$code" 'FNR % 256 == code && NF { print FILENAME ":" FNR ": " $0 }' \
            "$here/$fixture" "$here/guest.h" >&2
    fi
    fail "$name: failed with status $status (124 or 137: timeout); see $log"
}

# An asterisk extends an override to DLLs that are loaded by path. Without mscoree and
# mshtml, a new prefix does not offer to install Mono and Gecko.
run reference wine.log env "WINEDLLOVERRIDES=d3d9,*d3d9,wined3d,*wined3d=b;mscoree,mshtml=" \
    LIBGL_ALWAYS_SOFTWARE=1 WINEDEBUG=+loaddll,+d3d "$WINE" ./resident-scene.exe

# Confirm that Wine's own DLLs rendered the reference, with Mesa's OpenGL.
log=$out/reference/wine.log
evidence=$out/reference/evidence.txt
for dll in d3d9 wined3d; do
    loads=$(grep -aiE "Loaded L\".*[\\]$dll\.dll\" at " "$log") || fail "no $dll.dll load in $log"
    ! grep -qvE ': builtin[[:space:]]*$' <<<"$loads" || fail "$dll.dll was not Wine's builtin; see $log"
    echo "$loads" >>"$evidence"
done
renderer=$(grep -aE 'trace:d3d:[[:alnum:]_]+ GL_(VENDOR|RENDERER|VERSION): ' "$log" | sort -u) || true
[[ $renderer == *GL_RENDERER* && $renderer == *Mesa* ]] || fail "no Mesa OpenGL renderer in $log"
echo "$renderer" >>"$evidence"

if [[ -n $guest ]]; then
    # One line for each successful Present: frame, width, height, D3DFMT_X8R8G8B8.
    for ((index = 0; index < frames; ++index)); do printf '%d\t320\t200\t22\n' "$index"; done |
        cmp - "$out/reference/index.tsv" || fail "the reference did not present exactly $frames frames"
fi
python3 - "$out/reference" "$frames" <<'EOF'
import pathlib, sys
from PIL import Image

directory, frames = pathlib.Path(sys.argv[1]), int(sys.argv[2])
size = (320, 200)
images = set()
for index in range(frames):
    path = directory / f"{index}.bgra"
    data = path.read_bytes() if path.is_file() else sys.exit(f"resident-scene.sh: {path} is missing")
    if len(data) != size[0] * size[1] * 4:
        sys.exit(f"resident-scene.sh: {path} has {len(data)} bytes, expected {size[0] * size[1] * 4}")
    image = Image.frombytes("RGB", size, data, "raw", "BGRX")
    image.save(path.with_suffix(".png"))
    images.add(image.tobytes())
if len(images) != frames:
    sys.exit("resident-scene.sh: the reference frames are not all different")
EOF
echo "PASS: $fixture with builtin d3d9.dll"

run engine replay.log env "WINEDLLOVERRIDES=d3d9,*d3d9=n;mscoree,mshtml=" WINEDEBUG=-all \
    dotnet fsi --quiet --nologo "$stage/win/d3d9/tests/resident-scene-replay.fsx" \
    "$WINE" ./resident-scene.exe "$out/reference" ${guest:+--timing}
cat "$out/engine/replay.log"
# The timing guest saves no readbacks. The replay has compared every image it presented.
if [[ -z $guest ]]; then
    different=
    for index in 0 1 2; do
        cmp "$out/reference/$index.bgra" "$out/engine/$index.bgra" || different+=" $index"
    done
    [[ -z $different ]] || fail "readback differs from the reference in frames:$different"
fi
echo "PASS: $fixture with our d3d9.dll; evidence in $out"
