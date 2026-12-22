#!/usr/bin/env bash
# J2 claim: unseeded ADL-S boot with an HDMI 4K60 sink (594 MHz TMDS, SCDC
# scrambling); OS modeset + Linux strict reverse takeover (accept_modeset.sh).
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../../.." && pwd)"
NAME=s-hdmi4k EXTRA_MODEL_ARGS="--ext-sink hdmi:3840x2160" exec bash "$ROOT/models/gpu/harness/accept_modeset.sh"
