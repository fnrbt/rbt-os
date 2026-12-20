#!/bin/sh
set -eu
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
app="${BROWSER_BIN:-$here/../../../browser/app/bin/Debug/net10.0}"
export JS_SNAPSHOT_LOAD="$app/js-runtime-blv4.fsharp+javascript.snap"
dotnet build "$here/Frames.fsproj" -p:BrowserBin="$app" --nologo -v:q >&2
exec dotnet "$here/bin/Debug/net10.0/Frames.dll" "$@"
