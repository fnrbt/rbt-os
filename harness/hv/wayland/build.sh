#!/usr/bin/env bash
# Build native Linux binaries; OUT must be a private writable directory.
set -euo pipefail
[[ $# == 1 && $1 = /* ]] || { echo "usage: $0 ABSOLUTE_OUT_DIR" >&2; exit 2; }
dir=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$1"
# Set WAYLAND_CFLAGS to use headers in an extracted SDK without installing it.
if [[ ${WAYLAND_CFLAGS+x} ]]; then
    read -r -a flags <<< "$WAYLAND_CFLAGS"
else
    read -r -a flags <<< "$(pkg-config --cflags wayland-server wayland-client)"
fi
"${CC:-cc}" -std=c11 -O2 -Wall -Wextra "${flags[@]}" "$dir/server.c" -o "$1/wayland-forward" -l:libwayland-server.so.0
"${CC:-cc}" -std=c11 -O2 -Wall -Wextra "${flags[@]}" "$dir/client.c" -o "$1/wayland-client-proof" -l:libwayland-client.so.0
