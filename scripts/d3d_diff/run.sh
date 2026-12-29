#!/usr/bin/env bash
# run.sh FRAMES MANIFEST.json OUTDIR
#   Replay captured frames on software GL and compare the presents with the manifest.
#   OUTDIR may be reused: only presents listed in this replay's index.tsv are compared.
#   Unrelated files are left alone, and so are images of an earlier, longer replay.
#   FRAMES and MANIFEST may be OUTDIR's own prefix.frames and prefix.json.
# run.sh
#   Quick check: test the comparer, then capture and compare the D3D9 pipeline test.
#   The capture, images and metrics are kept, and their directory is printed.
set -euo pipefail
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)

compare() {
    local frames manifest out path status=0
    frames=$(realpath -e -- "$1")
    manifest=$(realpath -e -- "$2")
    mkdir -p -- "$3"
    out=$(realpath -e -- "$3")

    # Refuse, before changing anything, inputs that the replay or comparison would overwrite.
    for path in "$out"/{index.tsv,renderer.txt,metrics.json,replay.stdout.log,replay.stderr.log} \
        "$out"/[0-9]*.{software,virgl}.{bgra,png} "$out"/[0-9]*.heatmap.png; do
        if [[ $path -ef $frames || $path -ef $manifest ]]; then
            echo "run.sh: input would be overwritten; use a different OUTDIR: $path" >&2
            return 2
        fi
    done
    # Replay.fsx may fail before it truncates index.tsv, so clear earlier results here.
    for path in "$out"/{index.tsv,renderer.txt,metrics.json,replay.stdout.log,replay.stderr.log} \
        "$out"/prefix.{frames,json}; do
        [[ $path -ef $frames || $path -ef $manifest ]] || rm -f -- "$path"
    done

    # Show and log both streams separately; pipefail passes on the replay's status.
    {
        EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 \
            dotnet fsi --exec "$here/Replay.fsx" "$frames" "$out" 2>&1 >&3 |
            tee -- "$out/replay.stderr.log" >&2
    } 3>&1 | tee -- "$out/replay.stdout.log" || status=$?
    if [[ $status != 0 ]]; then
        {
            echo "run.sh: replay failed with status $status"
            echo "  trace: $frames"
            echo "  logs:  $out/replay.stdout.log"
            echo "         $out/replay.stderr.log"
            printf '  rerun: bash %q %q %q %q\n' "$here/run.sh" "$frames" "$manifest" "$out"
        } >&2
        return "$status"
    fi
    python3 "$here/compare.py" "$frames" "$manifest" "$out"
}

case $# in
    0)
        python3 "$here/test_compare.py"
        work=$(mktemp -d "${TMPDIR:-/tmp}/d3d-diff.XXXXXXXX")
        trap 'status=$?; if [[ $status == 0 ]]; then echo "run.sh: passed; artifacts kept in $work"; else echo "run.sh: failed; artifacts kept in $work" >&2; fi' EXIT
        bash "$here/capture.sh" "$here/../../user/win/d3d9/tests/pipeline.c" "$work/capture"
        compare "$work/capture/frames" "$here/pipeline.json" "$work/output"
        ;;
    3) compare "$@" ;;
    *)
        echo 'usage: run.sh [FRAMES MANIFEST.json OUTDIR]' >&2
        exit 2
        ;;
esac
