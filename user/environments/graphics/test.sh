#!/usr/bin/env bash
# Usage: test.sh OUT. Opt-in POSIX SDK test on a physical GPU; exits 77 when OUT has no image.
set -euo pipefail

# NT has its own hardware graphics test, which runs through serve.sh.
if [[ "${RBT_ENVIRONMENT:-}" == nt ]]; then
    echo "POSIX graphics test does not apply to RBT_ENVIRONMENT=nt" >&2
    exit 0
fi

if [[ $# -ne 1 ]]; then
    echo "usage: test.sh OUT" >&2
    exit 2
fi
out="$(realpath -m -- "$1")"
if [[ ! -e "$out/librbt_posix.so.1" ]]; then
    echo "SKIP: $out/librbt_posix.so.1 is missing; nothing was tested" >&2
    exit 77
fi

source "$(dirname -- "${BASH_SOURCE[0]}")/serve.sh"
export EGL_PLATFORM=surfaceless
bash "$here/../posix/graphics/sdk.sh" "$out"
exec "${fsi[@]}" "-r:$out/RbtGlAbi.dll" Posix.fsx "$out"
