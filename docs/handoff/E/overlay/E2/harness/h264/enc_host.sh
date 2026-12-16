#!/usr/bin/env bash
# Software H.264 encoder (os/h264enc.fs) on the host through fsc, checked by
# ffmpeg: the stream decodes without errors, the frame count matches, the
# decoder's output equals the encoder's recon bit-exactly (no drift), and the
# PSNR against the source is above a threshold.
# usage: harness/h264/enc_host.sh [WORKDIR]
set -euo pipefail
R=$(cd "$(dirname "$0")/../.." && pwd)
cd "$R"
W=${1:-${WORKDIR:-$R/.cache/h264-host}}
mkdir -p "$W"
{ cat harness/h264/enc_host_pre.fsx; tail -n +3 os/h264enc.fs; cat harness/h264/enc_host_main.fsx; } > "$W/enc_host.fsx"
FSC=${FSC:-$(tools/build/b path fsc | tail -1)}
tools/build/b slot -- "$FSC" "$W/enc_host.fsx" > "$W/out.txt" 2> "$W/fsc.err" || { tail -20 "$W/fsc.err"; echo "FAIL: fsc"; exit 1; }
python3 -I harness/h264/check_stream.py "$W/out.txt" "$W" 176 144
