#!/usr/bin/env bash
# Host-only Render/1 conformance: software device against a physical Vulkan GPU.
# Usage: RBT_GPU_SRC=/abs/rbt-gpu/src test.sh [--replay PATH [PATH ...] | --posix OUT]
#   (no arguments)  draw the host GLES test's triangle through both shader frontends
#   --replay        replay captured RND1 files only
#   --posix         run ../../graphics/test.sh OUT, then replay the frames it submitted
# Set RBT_VULKAN=1 to decode SPIR-V with the GPU worker, as captures of Vulkan clients need.
set -euo pipefail

usage() {
    echo "usage: test.sh [--replay PATH [PATH ...] | --posix OUT]" >&2
    exit 2
}

tests="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
environments="$tests/../.."

makeTemp() {
    tmp="$(mktemp -d)"
    trap 'rm -rf -- "$tmp"' EXIT
    tmp="$(realpath -- "$tmp")"
}

# Every path is absolute before serve.sh changes directory.
if [[ $# -eq 0 ]]; then
    makeTemp
    bash "$environments/posix/vulkan/shader/fixtures.sh" "$tmp"
    args=("$tmp")
elif [[ "$1" == --replay && $# -ge 2 ]]; then
    args=(--replay)
    for path in "${@:2}"; do
        path="$(realpath -e -- "$path")"
        args+=("$path")
    done
elif [[ "$1" == --posix && $# -eq 2 && -n "$2" ]]; then
    out="$(realpath -m -- "$2")"
    makeTemp
    RBT_ENVIRONMENT=posix RBT_RENDER_CAPTURE="$tmp/posix.rnd1" bash "$environments/graphics/test.sh" "$out"
    args=(--replay "$tmp/posix.rnd1")
else
    usage
fi

source "$environments/graphics/serve.sh" # Sets fsi and the ICD, and changes directory.

# A replay must not record itself.
if [[ "${args[0]}" == --replay ]]; then unset RBT_RENDER_CAPTURE; fi

# Not exec, which would skip the cleanup trap.
"${fsi[@]}" "$tests/Conformance.fsx" "${args[@]}"
