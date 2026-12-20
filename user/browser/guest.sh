#!/usr/bin/env bash
# Link the production BLV4 snapshot + document as a freestanding x86-64 ELF.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
[[ $# = 1 || $# = 2 ]] || { echo "usage: $0 IMAGE.pages [HTML]" >&2; exit 2; }
output=$(realpath -m -- "$1")
html=$(realpath -- "${2:-$here/tile.html}")
app=$(realpath -- "${BROWSER_BIN:-$here/../../../browser/app/bin/Debug/net10.0}")
export JS_SNAPSHOT_LOAD="$app/js-runtime-blv4.fsharp+javascript.snap"
unset JS_SNAPSHOT_ALLOW_STALE JS_SNAPSHOT_SAVE JS_GC_STRESS JS_GC_STRESS_FULL JS_GC_POISON
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work DOTNET_PROCESSOR_COUNT=${DOTNET_PROCESSOR_COUNT:-2}
cd "$work"
dotnet build "$here/EngineImage.fsproj" -p:BrowserBin="$app" --artifacts-path "$work/out" --nologo -v:q
dotnet "$work/out/bin/EngineImage/debug/EngineImage.dll" "$html" "$work/engine.pages"
install -m 0755 engine.pages "$output"
