#!/usr/bin/env bash
# Build libvfio-user into models/gpu/native/prefix from scratch.
#
#   models/gpu/native/build.sh          # incremental
#   CLEAN=1 models/gpu/native/build.sh  # wipe clones/build/prefix first
#
# Requirements: git, gcc, ninja, cmake, pkg-config, python3.
# meson is not packaged here, so it is cloned and run from source.
# json-c / cmocka: system packages are used if pkg-config finds them,
# otherwise they are built from source into the same prefix.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$HERE"

PREFIX="$HERE/prefix"
LIBVFIO_USER_REPO="${LIBVFIO_USER_REPO:-https://github.com/nutanix/libvfio-user.git}"
LIBVFIO_USER_REF="${LIBVFIO_USER_REF:-4db31778cd2a065c0d5e6326b1d7dcb7302738d5}"
MESON_REF="${MESON_REF:-1.6.1}"
JSONC_REF="${JSONC_REF:-json-c-0.18-20240915}"
CMOCKA_REF="${CMOCKA_REF:-cmocka-1.1.7}"

if [[ "${CLEAN:-0}" = "1" ]]; then
    rm -rf src meson build prefix deps
fi
mkdir -p "$PREFIX" deps

export PKG_CONFIG_PATH="$PREFIX/lib/pkgconfig:$PREFIX/lib/x86_64-linux-gnu/pkgconfig:${PKG_CONFIG_PATH:-}"

# --- meson (pure python, run from source) ---
if [[ ! -f meson/meson.py ]]; then
    git clone -q --depth 1 -b "$MESON_REF" https://github.com/mesonbuild/meson.git meson
fi
MESON=(python3 "$HERE/meson/meson.py")

# --- json-c ---
if ! pkg-config --exists json-c; then
    echo "[build] json-c not found; building from source"
    [[ -d deps/json-c ]] || git clone -q --depth 1 -b "$JSONC_REF" https://github.com/json-c/json-c.git deps/json-c
    cmake -S deps/json-c -B deps/json-c-build -DCMAKE_INSTALL_PREFIX="$PREFIX" \
        -DCMAKE_INSTALL_LIBDIR=lib -DBUILD_TESTING=OFF -DBUILD_STATIC_LIBS=OFF -DDISABLE_WERROR=ON
    cmake --build deps/json-c-build -j"$(nproc)"
    cmake --install deps/json-c-build
fi

# --- cmocka (meson.build requires it unconditionally; only used by tests) ---
if ! pkg-config --exists cmocka; then
    echo "[build] cmocka not found; building from source"
    [[ -d deps/cmocka ]] || git clone -q --depth 1 -b "$CMOCKA_REF" https://git.cryptomilk.org/projects/cmocka.git deps/cmocka
    cmake -S deps/cmocka -B deps/cmocka-build -DCMAKE_INSTALL_PREFIX="$PREFIX" \
        -DCMAKE_INSTALL_LIBDIR=lib -DUNIT_TESTING=OFF -DWITH_EXAMPLES=OFF
    cmake --build deps/cmocka-build -j"$(nproc)"
    cmake --install deps/cmocka-build
fi

# --- libvfio-user ---
if [[ ! -d src/.git ]]; then
    git clone -q "$LIBVFIO_USER_REPO" src
    git -C src checkout -q "$LIBVFIO_USER_REF"
fi
# Local patches (QEMU 10.x vfio-user DMA_READ/WRITE layout); idempotent.
for p in "$HERE"/patches/*.patch; do
    [[ -e "$p" ]] || continue
    if git -C src apply --check "$p" 2>/dev/null; then
        git -C src apply "$p"
        echo "[build] applied $(basename "$p")"
    elif git -C src apply --reverse --check "$p" 2>/dev/null; then
        : # already applied
    else
        echo "[build] patch $(basename "$p") does not apply" >&2
        exit 1
    fi
done

if [[ ! -f build/build.ninja ]]; then
    "${MESON[@]}" setup build src \
        --prefix "$PREFIX" --libdir lib \
        --buildtype release -Ddebug-logs=disabled -Drpath=enabled \
        -Dwerror=false
fi
ninja -C build
"${MESON[@]}" install -C build --no-rebuild >/dev/null

ls -l "$PREFIX/lib/libvfio-user.so"*
echo "[build] libvfio-user installed into $PREFIX"
