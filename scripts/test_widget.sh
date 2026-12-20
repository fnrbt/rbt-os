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

# Also run the caller-driven UI under Dinah's Linux JIT. Drive its public
# event interface and replay the emitted controls through the XRGB backend.
dinah=${DINAH:-../dinah/dinah}
lib=$(dirname "$(realpath "$dinah")")/lib
"$dinah" native-vm "$work/runner" --binary --load --source
"$dinah" native-unit scripts/test_widget_timer.dinah "$work/test.host"
for src in "$lib/reactive" "$lib/layout" user/dinah/widget-{timer,frames}; do
    name=${src##*/}
    "$dinah" native-unit "$src.dinah" "$work/${name#widget-}.host"
done
dotnet fsi --exec scripts/test_widget_timer.fsx "$work"
