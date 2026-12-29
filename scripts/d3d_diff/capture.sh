#!/usr/bin/env bash
# Build SOURCE.c's PipelineTest against the D3D9 engine, run it natively, and leave
# the frames it submits in OUTDIR/frames. If a check in SOURCE.c fails, native-run
# prints its line to standard error, always under the name pipeline.c.
set -euo pipefail
if (( $# < 2 )); then
    echo 'usage: capture.sh SOURCE.c OUTDIR [extra.obj ...]' >&2
    exit 2
fi
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
mkdir -p -- "$2"
out=$(realpath -e -- "$2")
# Before anything else can fail, so that no failure leaves an earlier capture.
rm -f -- "$out/frames"
source=$(realpath -e -- "$1")
[[ -f $source ]] || { echo "capture.sh: not a file: $1" >&2; exit 2; }
shift 2

# Numbered links keep the link order and allow any object path or repeated name.
objects=$(mktemp -d "$out/.objects.XXXXXXXX")
trap 'rm -rf -- "$objects"' EXIT
index=0
for object in "$@"; do
    path=$(realpath -e -- "$object")
    [[ -f $path ]] || { echo "capture.sh: not a file: $object" >&2; exit 2; }
    ln -s -- "$path" "$objects/$(printf '%06d' "$index").obj"
    index=$((index + 1))
done

status=0
D3D9_NATIVE_TEST=1 D3D9_NATIVE_SOURCE=$source D3D9_NATIVE_OBJECTS=$objects \
    bash "$root/user/win/build-client.sh" "$out" --d3d9-engine || status=$?
if [[ $status != 0 ]]; then
    rm -f -- "$out/frames"
    exit "$status"
fi
[[ -s $out/frames ]] || { echo "capture.sh: $source submitted no frames" >&2; exit 1; }
