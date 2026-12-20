#!/usr/bin/env bash
# Host VM -> VmWire -> .NET and native retained renderer. With BROWSER_IMAGE
# the exact freestanding ELF must send byte-identical frames. No EFI required.
set -euo pipefail
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work DOTNET_PROCESSOR_COUNT=${DOTNET_PROCESSOR_COUNT:-2}
app=$(realpath "${BROWSER_BIN:-../browser/app/bin/Debug/net10.0}")
export JS_SNAPSHOT_LOAD=$app/js-runtime-blv4.fsharp+javascript.snap
compiler=("${RBTC:-$(tools/build/b path rbtc)}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi

dotnet build user/browser/Frames.fsproj -p:BrowserBin="$app" --artifacts-path "$work/out" --nologo -v:q
for mode in legacy left right; do
    args=()
    imports=1
    if [[ $mode != legacy ]]; then args=("$mode"); imports=0; fi
    printf 'a Rs s' | BROWSER_IMPORTS=$imports \
        dotnet "$work/out/bin/Frames/debug/Frames.dll" "${args[@]}" >"$work/$mode.wire"
    if [[ -n ${BROWSER_IMAGE:-} ]]; then
        case $mode in
            legacy) greeting='?' ;;
            left) greeting='\x80' ;;
            right) greeting='\x81' ;;
        esac
        printf '%ba Rs s' "$greeting" | timeout 5 "$BROWSER_IMAGE" >"$work/$mode.native"
        cmp "$work/$mode.wire" "$work/$mode.native"
    fi
done

dotnet fsi --exec scripts/test_browser_scene.fsx "$work"
"${compiler[@]}" --run --entry main ../rbt-compiler/stdlib/BitConverter.fs \
    ../rbt-composit/src/ScenePolicy.fs ../rbt-renderer/{PixelRaster,RectScene}.fs \
    user/browser/{BrowserPaint,SceneChecks}.fs "$work/Probe.fs" 2>&1 | tee "$work/native.log"
grep -qx 'result 42' "$work/native.log"
echo 'PASS: native display list pixels and damage'
