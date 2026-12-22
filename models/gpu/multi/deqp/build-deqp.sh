#!/bin/bash
# Build dEQP-GLES2 / dEQP-GLES3 (surfaceless target) for the deqp multi hook.
#   models/gpu/multi/deqp/build-deqp.sh [DEQP_DIR]   (default .cache/deqp)
# Version: opengl-es-cts-3.2.14.1, the DEQP_GLES_VERSION of Mesa's CI
# (.gitlab-ci/container/build-deqp.sh).  Sources are fetched into
# DEQP_DIR/src (about 2 GB with the external repos fetch_sources.py pulls; the
# GLES modules build only zlib/libpng of them), the build goes to DEQP_DIR/build
# and the result to DEQP_DIR/gles{2,3}.  Needs cmake, ninja, a C++ compiler,
# the EGL headers (libegl-dev) and the host Mesa libEGL/libGLESv2.  GLES2/GLES3
# headers come from DEQP_GLES_HEADERS (a Mesa source tree's include/) when the
# system has none.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../../../.." && pwd)
D=${1:-$ROOT/.cache/deqp}
TAG=opengl-es-cts-3.2.14.1
mkdir -p "$D"
if [[ ! -d "$D/src/.git" ]]; then
    git init -q "$D/src"
    git -C "$D/src" remote add origin https://github.com/KhronosGroup/VK-GL-CTS.git
    git -C "$D/src" fetch -q --depth 1 origin "refs/tags/$TAG"
    git -C "$D/src" checkout -q FETCH_HEAD
    python3 -I "$D/src/external/fetch_sources.py"
fi
SYS=$D/sys; mkdir -p "$SYS/include" "$SYS/lib"
if [[ ! -r /usr/include/GLES2/gl2.h ]]; then
    [[ -n "${DEQP_GLES_HEADERS:-}" ]] || { echo "no GLES headers: set DEQP_GLES_HEADERS=<mesa>/include"; exit 1; }
    cp -r "$DEQP_GLES_HEADERS/GLES2" "$DEQP_GLES_HEADERS/GLES3" "$SYS/include/"
fi
for l in /usr/lib/x86_64-linux-gnu/libGLESv2.so.2; do ln -sf "$l" "$SYS/lib/libGLESv2.so"; done
cmake -S "$D/src" -B "$D/build" -G Ninja -DDEQP_TARGET=surfaceless -DCMAKE_BUILD_TYPE=Release \
    "-DSELECTED_BUILD_TARGETS=deqp-gles2;deqp-gles3" \
    -DCMAKE_INCLUDE_PATH="$SYS/include" -DCMAKE_LIBRARY_PATH="$SYS/lib"
nice -n 15 ninja -C "$D/build" -j "${JOBS:-4}" modules/gles2/deqp-gles2 modules/gles3/deqp-gles3
for m in gles2 gles3; do
    rm -rf "${D:?}/$m"; mkdir -p "$D/$m"
    cp "$D/build/modules/$m/deqp-$m" "$D/$m/"; strip "$D/$m/deqp-$m"
    cp -r "$D/build/modules/$m/$m" "$D/$m/"
    # the case list (TEST: lines), from a host llvmpipe run
    (cd "$D/$m" && EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 ./deqp-$m --deqp-runmode=txt-caselist \
        --deqp-surface-width=256 --deqp-surface-height=256 --deqp-surface-type=pbuffer \
        --deqp-gl-config-name=rgba8888d24s8ms0 >/dev/null)
    mv "$D/$m"/dEQP-*-cases.txt "$D/"
done
# the mustpass lists Mesa CI's iris-adl job runs (gles2-main, gles3-main)
mkdir -p "$D/mustpass"
cp "$D/src/external/openglcts/data/gl_cts/data/mustpass/gles/aosp_mustpass/main/"gles{2,3}-main.txt "$D/mustpass/"
echo "deqp in $D: $(grep -c TEST: "$D"/dEQP-GLES2-cases.txt) GLES2, $(grep -c TEST: "$D"/dEQP-GLES3-cases.txt) GLES3 cases"
