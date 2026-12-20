#!/usr/bin/env bash
# Link the production BLV4 snapshot + document as a freestanding x86-64 ELF.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
[[ $# = 1 || $# = 2 ]] || { echo "usage: $0 IMAGE.pages [HTML|--live]" >&2; exit 2; }
output=$(realpath -m -- "$1")
live=false
if [[ ${2:-} == --live ]]; then
    live=true
    roots=$(realpath -- "${BROWSER_CA_BUNDLE:?pass a trusted PEM root bundle}")
    html=
else
    html=$(realpath -- "${2:-$here/tile.html}")
fi
app=$(realpath -- "${BROWSER_BIN:-$here/../../../browser/app/bin/Debug/net10.0}")
export JS_SNAPSHOT_LOAD="$app/js-runtime-blv4.fsharp+javascript.snap"
unset JS_SNAPSHOT_ALLOW_STALE JS_SNAPSHOT_SAVE JS_GC_STRESS JS_GC_STRESS_FULL JS_GC_POISON
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work DOTNET_PROCESSOR_COUNT=${DOTNET_PROCESSOR_COUNT:-2}
cd "$work"
if $live; then bash "$here/tls/build.sh" tls.a "$roots"; fi
dotnet build "$here/EngineImage.fsproj" -p:BrowserBin="$app" -p:LiveBrowser="$live" --artifacts-path "$work/out" --nologo -v:q
dotnet "$work/out/bin/EngineImage/debug/EngineImage.dll" "$html" "$work/engine.pages"
if $live && [[ ${CHECK_BROWSER_RESOURCES:-0} == 1 ]]; then
    python3 "$here/../../scripts/test_browser_resources.py" "$work"
fi
install -m 0755 engine.pages "$output"
