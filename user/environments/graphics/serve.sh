#!/usr/bin/env bash
# Serves Render/1 on stdin/stdout from a physical GPU. test.sh sources this for the shared setup.
set -euo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
: "${RBT_GPU_SRC:?set RBT_GPU_SRC to the absolute path of rbt-gpu/src}"
if [[ "$RBT_GPU_SRC" != /* || ! -d "$RBT_GPU_SRC" ]]; then
    echo "RBT_GPU_SRC must be an absolute existing directory: $RBT_GPU_SRC" >&2
    exit 2
fi
export VK_DRIVER_FILES="${VK_DRIVER_FILES:-/usr/share/vulkan/icd.d/intel_icd.json}"
fsi=(dotnet fsi --quiet --noninteractive "-I:$RBT_GPU_SRC")
# RBT_VULKAN=1 adds the SPIR-V decoder from the GPU worker sources.
if [[ "${RBT_VULKAN:-}" == 1 ]]; then
    RBT_GPU_WORKER="${RBT_GPU_WORKER:-$here/../../gpu-worker}"
    if [[ "$RBT_GPU_WORKER" != /* || ! -d "$RBT_GPU_WORKER" ]]; then
        echo "RBT_GPU_WORKER must be an absolute existing directory: $RBT_GPU_WORKER" >&2
        exit 2
    fi
    fsi+=(--define:RBT_VULKAN "-I:$RBT_GPU_WORKER")
fi
cd -- "$here"

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    exec "${fsi[@]}" Serve.fsx
fi
