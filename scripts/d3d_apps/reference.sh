#!/usr/bin/env bash
# Render a D3D9 consumer with stock WineD3D, as a reference for RBT's renderer.
# Usage: [WINE_BIN=/absolute/path/wine] bash scripts/d3d_apps/reference.sh MODE OUTDIR [SOURCE.c]
#
# MODE:
#   pipeline, multipass, hdr, mrt
#                        user/win/d3d9/tests/MODE.c, or SOURCE.c if given
#   shader-constants     likewise, but built with SHADER_CONSTANTS_VALID_ONLY: the same
#                        frames, without the checks that RBT rejects invalid input
#   custom               SOURCE.c, which provides PipelineTest(HWND)
#   textures             Tutorial 05 at 320x200, t=1000
#   textures-guest       Tutorial 05 at 292x272, t=0,22,172
#   nuklear              Nuklear's Demo window only, 800x600
#   nuklear-guest        Nuklear's full GUI with Overview, initial frame
#
# OUTDIR must be absent or empty; an existing reference is never overwritten.
# A finished reference has "status: complete" as the last line of provenance.txt.
#
# The textures modes save each SetTransform call's exact bytes as OUTDIR/inputs.txt,
# three lines per time. To compare inputs with the native render, which is at t=1000:
#   cmp REFERENCE_OUTDIR/inputs.txt TEXTURES_SH_OUTDIR/inputs.txt    (MODE textures)
#
# Setup is as for common.sh, plus Wine, xvfb-run, flock and python3. Environment:
#   WINE_BIN              absolute path to Wine (default: wine from PATH)
#   WINEPREFIX            absolute prefix to use and keep, initialized only if
#                         needed; runs sharing it take turns through the sibling
#                         WINEPREFIX.lock (default: a new private sibling of
#                         OUTDIR, removed on exit)
#   WIDTH, HEIGHT, TIMES  textures modes only; TIMES is a comma-separated list of ms
#   EXPECTED_FRAMES       pipeline, multipass, hdr, mrt, shader-constants and custom
#                         only: exact number of index.tsv lines (default: 2; custom:
#                         at least one)
#   NK_ZERO_VERTICES=1    nuklear modes only: zero vertices before nk_convert;
#                         OUTDIR/arm.txt says raw or zero-vertices
#   NK_AUDIT_INPUTS=1     nuklear only, not nuklear-guest: save the NKINPUT
#                         command stream as OUTDIR/inputs.txt
#   REFERENCE_TIMEOUT     seconds allowed for the render (default: 180)
set -euo pipefail

die() { echo "reference.sh: $*" >&2; exit 1; }
usage() {
    echo "usage: [WINE_BIN=/absolute/path/wine] bash ${0##*/} MODE OUTDIR [SOURCE.c]" >&2
    echo "modes: pipeline multipass hdr mrt shader-constants custom" \
        "textures textures-guest nuklear nuklear-guest" >&2
    exit 2
}

[[ $# == 2 || $# == 3 ]] || usage
mode=$1
outdir=$2
source_file=${3:-}
[[ -n $outdir ]] || usage
here=$(dirname -- "$(realpath -- "${BASH_SOURCE[0]}")")

variant=()
expected=
case $mode in
pipeline | multipass | hdr | mrt | shader-constants)
    source_file=${source_file:-$here/../../user/win/d3d9/tests/$mode.c}
    expected=${EXPECTED_FRAMES:-2}
    ;;
custom)
    [[ -n $source_file ]] || usage
    expected=${EXPECTED_FRAMES:-}
    ;;
textures | textures-guest)
    [[ $# == 2 ]] || usage
    if [[ $mode == textures ]]; then
        width=${WIDTH:-320} height=${HEIGHT:-200} times=${TIMES:-1000}
    else
        width=${WIDTH:-292} height=${HEIGHT:-272} times=${TIMES:-0,22,172}
    fi
    [[ $width =~ ^[1-9][0-9]*$ && $height =~ ^[1-9][0-9]*$ ]] ||
        die "WIDTH and HEIGHT must be positive integers"
    # No leading zeros: the list is pasted into C, where they would mean octal.
    [[ $times =~ ^(0|[1-9][0-9]*)(,(0|[1-9][0-9]*))*$ ]] ||
        die "TIMES must be comma-separated milliseconds"
    IFS=, read -ra time_list <<<"$times"
    expected=${#time_list[@]}
    variant=(-DREFERENCE_TEXTURES "-DREFERENCE_WIDTH=$width" "-DREFERENCE_HEIGHT=$height"
        "-DREFERENCE_TIMES=$times")
    ;;
nuklear | nuklear-guest)
    [[ $# == 2 ]] || usage
    expected=1
    zero=${NK_ZERO_VERTICES:-0}
    audit=${NK_AUDIT_INPUTS:-0}
    [[ $zero == [01] && $audit == [01] ]] ||
        die "NK_ZERO_VERTICES and NK_AUDIT_INPUTS must be 0 or 1"
    arm=raw
    [[ $zero == 0 ]] || arm=zero-vertices
    if [[ $mode == nuklear ]]; then
        variant=(-DREFERENCE_DEMO)
    else
        [[ $audit == 0 ]] || die "NK_AUDIT_INPUTS is not supported in nuklear-guest mode"
        variant=(-DREFERENCE_FULL_GUI)
    fi
    ;;
*) usage ;;
esac

[[ -z $expected || $expected =~ ^[1-9][0-9]*$ ]] ||
    die "EXPECTED_FRAMES must be a positive integer"
limit=${REFERENCE_TIMEOUT:-180}
[[ $limit =~ ^[1-9][0-9]*$ ]] || die "REFERENCE_TIMEOUT must be a positive integer"

if [[ -n $source_file ]]; then
    [[ -f $source_file ]] || die "no such source: $source_file"
    source_file=$(realpath -- "$source_file")
fi
for file in reference.c reference-entry.cpp exact.py; do
    [[ -f $here/$file ]] || die "missing $here/$file"
done
for tool in xvfb-run timeout flock python3 llvm-objcopy llvm-nm; do
    type -P "$tool" >/dev/null || die "$tool is not in PATH"
done

if [[ -n ${WINE_BIN:-} ]]; then
    [[ $WINE_BIN == /* ]] || die "WINE_BIN must be an absolute path: $WINE_BIN"
    wine=$WINE_BIN
else
    wine=$(type -P wine) || die "wine is not in PATH; set WINE_BIN"
    wine=$(realpath -s -- "$wine")
fi
[[ -f $wine && -x $wine ]] || die "not an executable: $wine"
[[ -z ${WINEPREFIX:-} || $WINEPREFIX == /* ]] || die "WINEPREFIX must be an absolute path"

if [[ -e $outdir || -L $outdir ]]; then
    [[ -d $outdir ]] || die "not a directory: $outdir"
    contents=$(find "$(realpath -- "$outdir")" -mindepth 1 -maxdepth 1 -print -quit)
    [[ -z $contents ]] || die "refusing to overwrite: $outdir is not empty"
fi

started=$(date -u +%Y-%m-%dT%H:%M:%SZ)

# Sets out, wincc and guest.
# shellcheck source=common.sh
source "$here/common.sh" "$outdir"

# Build the application object. Each rename is OLD=NEW, applied to a copy only.
renames=(Direct3DCreate9=ReferenceCreate9)
libraries=()
app_flags=()
case $mode in
pipeline | multipass | hdr | mrt | shader-constants | custom)
    app_flags=(-std=c23)
    # PIPELINE_NATIVE replaces the guest's Sleep(1) query waits with 5000 spin
    # polls, which is too short for pipeline.c on stock WineD3D.
    [[ $mode == pipeline ]] || app_flags+=(-DPIPELINE_NATIVE)
    # Stock WineD3D accepts some of the invalid input that RBT must reject.
    [[ $mode != shader-constants ]] || app_flags+=(-DSHADER_CONSTANTS_VALID_ONLY)
    app=$out/consumer.o
    "${wincc[@]}" "${app_flags[@]}" -c "$source_file" -o "$app"
    ;;
textures | textures-guest)
    BUILD_ONLY=1 GUEST_TRACE=0 bash "$here/textures.sh" "$out/build"
    app=$out/build/textures-obj/sample.o
    libraries=("$out/build/textures-obj/d3dx9.lib")
    renames+=(__imp_timeGetTime=__imp_ReferenceTimeGetTime)
    cp -- "$out/build/banana.bmp" "$out/banana.bmp"
    ;;
nuklear | nuklear-guest)
    echo "$arm" >"$out/arm.txt"
    BUILD_ONLY=1 REFERENCE_DEMO=1 NK_ZERO_VERTICES=$zero NK_AUDIT_INPUTS=$audit \
        bash "$here/nuklear.sh" "$out/build"
    if [[ $mode == nuklear ]]; then
        app=$out/build/nuklear-obj/host.obj
    else
        app=$out/build/nuklear-obj/main.obj
        renames+=(__imp_GetProcAddress=__imp_ReferenceGetProcAddress)
    fi
    ;;
esac

objcopy_flags=()
for rename in "${renames[@]}"; do
    objcopy_flags+=(--redefine-sym "$rename")
done
llvm-objcopy "${objcopy_flags[@]}" "$app" "$out/application.o"

# objcopy ignores absent symbols, which would silently bypass the readback.
symbols=$(llvm-nm "$out/application.o")
for rename in "${renames[@]}"; do
    grep -qwF -- "${rename#*=}" <<<"$symbols" ||
        die "$app does not reference ${rename%%=*}"
done

c_flags=(-std=c23 "${variant[@]}")
cxx_flags=(-std=c++17 -nostdinc++ -fno-exceptions -fno-rtti "${variant[@]}")
"${wincc[@]}" "${c_flags[@]}" -c "$here/reference.c" -o "$out/reference.o"
"${wincc[@]}" "${cxx_flags[@]}" -c "$here/reference-entry.cpp" -o "$out/reference-entry.o"
guest reference ReferenceEntry "$out/application.o" "$out/reference.o" \
    "$out/reference-entry.o" "${libraries[@]}"

# Wine searches the program's directory first, so it must hold no DLLs.
stray=$(find "$out" -maxdepth 1 -iname '*.dll' -print -quit)
[[ -z $stray ]] || die "unexpected DLL beside reference.exe: $stray"

wineserver=$(dirname -- "$wine")/wineserver
[[ -x $wineserver ]] || wineserver=$(type -P wineserver || true)

private_prefix=
cleanup() {
    local status=$?
    trap - EXIT
    if [[ -n $private_prefix ]]; then
        if [[ -n $wineserver ]]; then
            WINEPREFIX=$private_prefix "$wineserver" -k >/dev/null 2>&1 || true
            WINEPREFIX=$private_prefix timeout 20 "$wineserver" -w >/dev/null 2>&1 || true
        fi
        rm -rf -- "$private_prefix" ||
            echo "reference.sh: could not fully remove $private_prefix" >&2
    fi
    if ((status)); then
        echo "reference.sh: failed; $out is incomplete and is not a reference" >&2
    fi
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

lock_fd=
if [[ -n ${WINEPREFIX:-} ]]; then
    # Resolved, so that every spelling of a prefix shares one lock. Held until exit.
    prefix=$(realpath -m -- "$WINEPREFIX")
    exec {lock_fd}>>"$prefix.lock"
    flock "$lock_fd" || die "cannot lock $prefix.lock"
else
    private_prefix=$(mktemp -d -- "$(dirname -- "$out")/.${out##*/}.wineprefix.XXXXXX")
    prefix=$private_prefix
fi

screen='-screen 0 1280x1024x24 +extension GLX'
wine_env=(
    "WINEPREFIX=$prefix"
    'WINEDLLOVERRIDES=mscoree,mshtml=;d3d9,d3dx9_43,wined3d=b'
    'WINEDEBUG=-all,+loaddll,+d3d'
    LIBGL_ALWAYS_SOFTWARE=1
)
# Inherited settings that could inject code, or change the renderer or display.
wine_unset=(LD_PRELOAD WINEDLLPATH WINEARCH WINE_D3D_CONFIG WAYLAND_DISPLAY)
unset_flags=()
for name in "${wine_unset[@]}"; do
    unset_flags+=(-u "$name")
done

# headless SECONDS LOG ARG...: run Wine from OUTDIR on a private X server.
# timeout is innermost, so that xvfb-run survives it to stop its server.
headless() {
    local seconds=$1 log=$2
    shift 2
    (
        cd -- "$out"
        # A lingering wineserver must not inherit, and so keep, the prefix lock.
        [[ -z $lock_fd ]] || exec {lock_fd}>&-
        exec env "${unset_flags[@]}" "${wine_env[@]}" xvfb-run -a -s "$screen" \
            timeout --kill-after=10 "$seconds" "$wine" "$@"
    ) >"$log" 2>&1
}

wine_version=$(env "${unset_flags[@]}" "${wine_env[@]}" "$wine" --version 2>/dev/null) ||
    die "$wine --version failed"

provenance=$out/provenance.txt
quoted() {
    local label=$1
    shift
    printf '%s:' "$label"
    (($# == 0)) || printf ' %q' "$@"
    printf '\n'
}
{
    echo "reference: stock WineD3D, not native Windows"
    echo "mode: $mode"
    if [[ $mode == nuklear* ]]; then
        echo "arm: $arm"
        echo "NK_ZERO_VERTICES: $zero"
        echo "NK_AUDIT_INPUTS: $audit"
    fi
    echo "started: $started"
    echo "wine: $wine"
    echo "wine version: $wine_version"
    quoted "compiler" "${wincc[@]}"
    quoted "application flags" "${app_flags[@]}"
    quoted "reference.c flags" "${c_flags[@]}"
    quoted "reference-entry.cpp flags" "${cxx_flags[@]}"
    quoted "application object" "$app"
    quoted "objcopy flags" "${objcopy_flags[@]}"
    quoted "environment" "${wine_env[@]}"
    quoted "unset" "${wine_unset[@]}"
    quoted "xvfb screen" "$screen"
} >"$provenance"

if [[ -n $private_prefix || ! -f $prefix/drive_c/windows/system32/kernel32.dll ]]; then
    headless 120 "$out/wineboot.log" wineboot -i ||
        die "Wine prefix setup failed (status $?); see $out/wineboot.log"
fi

log=$out/reference.log
render_started=$(date -u +%Y-%m-%dT%H:%M:%SZ)
status=0
headless "$limit" "$log" "$out/reference.exe" || status=$?
render_finished=$(date -u +%Y-%m-%dT%H:%M:%SZ)
{
    echo "render started: $render_started"
    echo "render finished: $render_finished"
    echo "render exit status: $status"
} >>"$provenance"
if ((status == 124 || status == 137)); then
    die "render timed out or was killed after at most ${limit}s; see $log"
elif ((status)); then
    die "render failed with status $status; see $log"
fi

if [[ $mode == nuklear && $audit == 1 ]]; then
    grep -a '^NKINPUT ' "$log" >"$out/inputs.txt" || die "no NKINPUT lines in $log"
fi
if [[ $mode == textures* ]]; then
    grep -a '^TRANSFORM ' "$log" >"$out/inputs.txt" || die "no TRANSFORM lines in $log"
    total=$(grep -ac '' "$out/inputs.txt") || true
    valid=$(grep -acE '^TRANSFORM [0-9A-F]{8} [0-9A-F]{128}$' "$out/inputs.txt") || true
    # World, view and projection, once per time.
    wanted=$((3 * expected))
    ((total == wanted && valid == wanted)) ||
        die "$log has $total TRANSFORM lines ($valid well-formed), expected $wanted"
fi

# Confirm that Wine's own DLLs rendered this.
dlls=(d3d9 wined3d)
[[ $mode != textures* ]] || dlls+=(d3dx9_43)
for dll in "${dlls[@]}"; do
    loads=$(grep -aiE "Loaded L\".*[\\]$dll\.dll\" at " "$log") ||
        die "no $dll.dll load in $log"
    if grep -qvE ': builtin[[:space:]]*$' <<<"$loads"; then
        die "$dll.dll was not Wine's builtin; see $log"
    fi
    sed 's/^/loaded: /' <<<"$loads" >>"$provenance"
done

renderer=$(grep -aE '^([0-9a-f]+:)*trace:d3d:[[:alnum:]_]+ GL_(VENDOR|RENDERER|VERSION): ' "$log" |
    sort -u) || true
[[ $renderer == *GL_RENDERER* ]] || die "no GL_RENDERER in the Wine trace; see $log"
sed 's/^/renderer: /' <<<"$renderer" >>"$provenance"

[[ -s $out/index.tsv ]] || die "the renderer wrote no index.tsv; see $log"
frames=$(grep -c '' "$out/index.tsv")
if [[ -n $expected ]] && ((frames != expected)); then
    die "index.tsv has $frames lines, expected $expected"
fi
echo "frames: $frames (expected: ${expected:-at least 1})" >>"$provenance"

python3 "$here/exact.py" "$out"
png=$(find "$out" -path "$out/build" -prune -o -type f -name '*.png' -print -quit)
[[ -n $png ]] || die "exact.py produced no PNG"

inputs=("$here"/{reference.sh,common.sh,reference.c,reference-entry.cpp,exact.py} "$app" "$wine")
case $mode in
textures*) inputs+=("$here"/{textures.sh,transform-audit.h}
    "$out/build/textures-src/Textures.cpp") ;;
nuklear) inputs+=("$here"/{nuklear.sh,nuklear.c,nuklear-host.h}
    "$out/build/nuklear-src/demo/d3d9/main.c") ;;
nuklear-guest) inputs+=("$here/nuklear.sh" "$out/build/nuklear-src/demo/d3d9/main.c") ;;
*) inputs+=("$source_file") ;;
esac
if [[ $mode == nuklear* ]]; then
    if [[ $zero == 1 || $audit == 1 ]]; then
        inputs+=("$here/nk-input.h" "$out/build/nuklear-instrumented/demo/d3d9/main.c")
    fi
    [[ $audit == 0 ]] || inputs+=("$here/nk-audit.h")
fi
for dll in "${dlls[@]}"; do
    file=$prefix/drive_c/windows/system32/$dll.dll
    [[ ! -f $file ]] || inputs+=("$file")
done
{
    echo "sha256 inputs:"
    sha256sum -- "${inputs[@]}"
    echo "sha256 outputs:"
    (
        cd -- "$out"
        find . \( -path ./build -o -path ./lib \) -prune -o \
            -type f ! -name provenance.txt -print0 | sort -z | xargs -0 sha256sum --
    )
    echo "finished: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
    echo "status: complete"
} >>"$provenance"

echo "reference: $out ($frames frames, $wine_version)"
