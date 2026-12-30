#!/usr/bin/env bash
# Usage: RBT_GPU_SRC=/abs/rbt-gpu/src prepare.sh OUT
# Hook run by the parent build.sh for the opt-in POSIX Vulkan fragment.
# The SPIR-V written to OUT is consumer data only; nothing here is linked.
set -euo pipefail

exec bash "$(dirname -- "${BASH_SOURCE[0]}")/fixtures.sh" "$@"
