#!/usr/bin/env bash
# Linux native Dinah -> managed RBO vs. the same painter called by F#.
set -euo pipefail
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
bash tools/managed-rbo/scene.sh user/dinah/widget.dinah >"$work/dinah.log" || {
    grep -v '^WIDGET ' "$work/dinah.log" >&2 || :
    exit 1
}
dotnet fsi --exec scripts/test_widget.fsx "$work/dinah.log"
