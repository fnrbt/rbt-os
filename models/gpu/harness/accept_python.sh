#!/usr/bin/env bash
# Sanity baseline: same acceptance run against the Python backend.
set -uo pipefail
unset BACKEND_CMD
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
export WORKDIR="${WORKDIR:-$ROOT/models/gpu/runs/acceptpy-$(date +%m%d-%H%M%S)-$$}"
exec "$(dirname "${BASH_SOURCE[0]}")/run_linux_probe.sh"
