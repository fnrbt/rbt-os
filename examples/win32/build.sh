#!/usr/bin/env bash
# Cross-build every example without running any Windows UI.
set -eu
here=$(cd -- "$(dirname -- "$0")" && pwd)
root=$(cd -- "$here/../.." && pwd)
export TMPDIR="$root/.cache/win32-tmp"
mkdir -p "$TMPDIR"
for source in "$here"/*.fs; do
    demo=${source##*/}
    demo=${demo%.fs}
    case "$demo" in
        win32|reactive|win32ui|forms|launcher) continue ;;
    esac
    "$root/tools/build/b" slot -- dotnet publish "$here/examples.fsproj" \
        -p:Demo="$demo" -r win-x86 --self-contained false --nologo
done
