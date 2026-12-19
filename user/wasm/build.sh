#!/usr/bin/env bash
set -euo pipefail
if (( $# != 2 )); then echo 'usage: build.sh OUT.rbx INPUT.wasm' >&2; exit 2; fi
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
node "$here/lower.mjs" "$2" > "$work/Component.fs"
bash "$here/../boxes/build.sh" "$1" "$work/Component.fs"
