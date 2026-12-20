#!/usr/bin/env bash
# Independent upstream CMake/MinGW build, no ReactOS libraries or source patches.
# Called under the engine build lock. Inputs and outputs stay private to this cache.
set -euo pipefail
cd "$1"
fetch() {
    local file=$1 hash=$2 path=$3
    if [[ ! -f $file ]]; then
        curl -fsSL "https://archive.ubuntu.com/ubuntu/pool/universe/$path" -o "$file.part"
        echo "$hash  $file.part" | sha256sum -c --status
        mv "$file.part" "$file"
    else
        echo "$hash  $file" | sha256sum -c --status
    fi
}
# The module cache has MinGW's import libraries but only symlinks to its
# common headers. Keep these headers out of the ReactOS compilation.
fetch mingw-common.deb da9b2cb14134ca0ef3a31302df50295a2dd6fee7aa4fd888b11c6f72f8ab939e \
    m/mingw-w64/mingw-w64-common_13.0.0-2ubuntu1_all.deb
if [[ ! -d mingw-common ]]; then
    dpkg-deb -x mingw-common.deb mingw-common.tmp
    mv mingw-common.tmp mingw-common
fi
src=sgt-puzzles_20230410.71cf891
fetch "$src.orig.tar.xz" 09c8aa5af21a79e57feb4070501384f8e1195bb3675f69c1906565738dc5cd14 \
    "s/sgt-puzzles/$src.orig.tar.xz"
if [[ ! -d $src ]]; then
    mkdir -p "$src.tmp"
    tar -xf "$src.orig.tar.xz" -C "$src.tmp" --strip-components=1
    mv "$src.tmp" "$src"
fi
export C_INCLUDE_PATH="$PWD/mingw-common/usr/share/mingw-w64/include"
cmake -S "$src" -B puzzles-out -G Ninja -DCMAKE_POLICY_VERSION_MINIMUM=3.5 \
    -DCMAKE_SYSTEM_NAME=Windows -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_C_COMPILER=x86_64-w64-mingw32-gcc -DCMAKE_RC_COMPILER=x86_64-w64-mingw32-windres \
    -DCMAKE_RC_FLAGS=-DMINGW32_FIX \
    -DCMAKE_EXE_LINKER_FLAGS='-Wl,--image-base,0x8003e00000,--disable-auto-import,--no-insert-timestamp -s'
ninja -C puzzles-out -j"${JOBS:-6}" fifteen
cp puzzles-out/fifteen.exe out/fifteen.exe
