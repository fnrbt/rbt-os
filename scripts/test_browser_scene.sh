#!/usr/bin/env bash
# Host VM -> VmWire -> .NET and native retained renderer. No EFI required.
set -euo pipefail
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work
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
done

dotnet fsi --exec scripts/test_browser_scene.fsx "$work"
"${compiler[@]}" --run --entry main ../rbt-compiler/stdlib/BitConverter.fs \
    ../rbt-composit/src/ScenePolicy.fs ../rbt-renderer/{PixelRaster,RectScene}.fs \
    user/browser/{BrowserPaint,SceneChecks}.fs "$work/Probe.fs" 2>&1 | tee "$work/native.log"
grep -qx 'result 42' "$work/native.log"
echo 'PASS: native display list pixels and damage'
