#!/usr/bin/env bash
# Compile the document offline. Neither the browser nor .NET runs beside QEMU.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
[[ $# = 1 || $# = 2 ]] || { echo "usage: $0 IMAGE [HTML]" >&2; exit 2; }
mkdir -p "$here/../../.cache"
work=$(mktemp -d "$here/../../.cache/guest-js.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work
app=$(realpath "${BROWSER_BIN:-$here/../../../browser/app/bin/Debug/net10.0}")
dotnet build "$here/GuestPack.fsproj" -p:BrowserBin="$app" --artifacts-path "$work/out" --nologo -v:q
dotnet "$work/out/bin/GuestPack/debug/GuestPack.dll" "$app/js-runtime-blv4.fsharp+javascript.snap" "${2:-$here/tile.html}" "$1"
