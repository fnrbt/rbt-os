#!/usr/bin/env bash
# Usage: RBT_GPU_SRC=/abs/rbt-gpu/src fixtures.sh OUT
# Compiles the host GLES test's own shaders to OUT/triangle.{vert,frag}.spv.
set -euo pipefail

[[ $# -eq 1 && -n $1 ]] || { echo "usage: $0 OUT" >&2; exit 2; }
src=${RBT_GPU_SRC:?set to the absolute rbt-gpu src directory}
[[ $src == /* ]] || { echo "RBT_GPU_SRC must be absolute: $src" >&2; exit 2; }

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
host_test=$here/../../../../gpu-c/tests/host_gpu_c_test.c
for f in "$here/Fixtures.fsx" "$host_test" \
         "$src/Core/Ir.fs" "$src/Frontends/Glsl.fs" "$src/Backends/SpirV.fs"; do
    [[ -f $f && -r $f ]] || { echo "missing input: $f" >&2; exit 1; }
done

exec dotnet fsi --exec "-I:$src" "$here/Fixtures.fsx" "$1" "$host_test"
