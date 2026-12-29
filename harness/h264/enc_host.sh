#!/usr/bin/env bash
# Exercise the software encoder on the host and check the decoded stream.
set -euo pipefail
R=$(cd "$(dirname "$0")/../.." && pwd)
cd "$R"
W=${1:-${WORKDIR:-$R/.cache/h264-host}}
mkdir -p "$W"
{ cat harness/h264/enc_host_pre.fsx; tail -n +3 lib/media/h264enc.fs; cat harness/h264/enc_host_main.fsx; } > "$W/enc_host.fsx"
dotnet fsi --exec "$W/enc_host.fsx" > "$W/out.txt" 2> "$W/fsi.err" || { tail -20 "$W/fsi.err"; echo "FAIL: encoder host"; exit 1; }
python3 -I harness/h264/check_stream.py "$W/out.txt" "$W" 176 144
