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
# RBT_VULKAN=1 adds the direct SPIR-V policy decoder from services/graphics/DirectSpirV.fs.
if [[ "${RBT_VULKAN:-}" == 1 ]]; then
    RBT_GRAPHICS_SVC="${RBT_GRAPHICS_SVC:-$here/../../../services/graphics}"
    if [[ "$RBT_GRAPHICS_SVC" != /* || ! -d "$RBT_GRAPHICS_SVC" ]]; then
        echo "RBT_GRAPHICS_SVC must be an absolute existing directory: $RBT_GRAPHICS_SVC" >&2
        exit 2
    fi
    fsi+=(--define:RBT_VULKAN "-I:$RBT_GRAPHICS_SVC")
fi
cd -- "$here"

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    exec "${fsi[@]}" Serve.fsx
fi
