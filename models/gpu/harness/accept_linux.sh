#!/usr/bin/env bash
# Acceptance: canonical Linux i915 probe against BACKEND_CMD (the F# fake GPU).
# Usage: BACKEND_CMD=/path/to/fakegpu-exe models/gpu/harness/accept_linux.sh
# Exit 0 iff linux_verdict.py passes (VERDICT=strict default: clean dmesg +
# correct scanout from an enabled plane; VERDICT=lenient: checksum only).
set -uo pipefail
# In-QEMU model: BACKEND_MODE=inqemu [MODEL_SO=/path/model.so] (no BACKEND_CMD).
if [[ "${BACKEND_MODE:-vfio-user}" != "inqemu" && -z "${BACKEND_CMD:-}" ]]; then
    echo "accept_linux.sh: set BACKEND_CMD to the backend executable, or BACKEND_MODE=inqemu" >&2
    exit 2
fi
export BACKEND_CMD="${BACKEND_CMD:-}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
export WORKDIR="${WORKDIR:-$ROOT/models/gpu/runs/accept-$(date +%m%d-%H%M%S)-$$}"
exec "$(dirname "${BASH_SOURCE[0]}")/run_linux_probe.sh"
