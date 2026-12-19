#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath "$1")
mkdir -p "$2"
work=$(realpath "$2")
export TMPDIR=$work PATH="$cache/tools/usr/bin:$PATH"
export PYTHONPATH="$here/../../../user/nt/modules:$cache/pefile.whl"
(
    cd "$cache"
    exec 9>.build.lock
    flock 9
    export CPLUS_INCLUDE_PATH="$cache/tools/usr/include/x86_64-linux-gnu:$cache/tools/usr/include"
    ninja -C out -j"${JOBS:-4}" autochk
    python3 -B "$here/image.py" "$cache" "$work" prepare
    bash "$here/../combined/build.sh" "$cache" "$work" process
    python3 -B "$here/image.py" "$cache" "$work" pack
)
