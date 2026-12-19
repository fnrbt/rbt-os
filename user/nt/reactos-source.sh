#!/usr/bin/env bash
# Build-time inputs only. No runtime search paths, network or loader registry.
set -euo pipefail
[[ $# == 3 && $1 =~ ^[A-Za-z0-9_./+-]+$ && $1 != /* && $1 != *..* && $2 =~ ^[0-9a-f]{64}$ ]] || {
    echo 'usage: reactos-source.sh UPSTREAM_PATH SHA256 DESTINATION' >&2; exit 2;
}
pin=57f246028d7c0d0c4d31742f81d1becc991ff727
cache=${REACTOS_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos/$pin}
mkdir -p "$cache" "$(dirname "$3")"
if [[ ! -f $cache/$2 ]]; then
    tmp=$(mktemp "$cache/.source.XXXXXXXX")
    trap 'rm -f "$tmp"' EXIT
    curl -fsSL "https://raw.githubusercontent.com/reactos/reactos/$pin/$1" -o "$tmp"
    printf '%s  %s\n' "$2" "$tmp" | sha256sum --check --status
    mv "$tmp" "$cache/$2"
fi
cp "$cache/$2" "$3"
printf '%s  %s\n' "$2" "$3" | sha256sum --check --status || {
    echo "ReactOS checksum mismatch: $1" >&2; exit 1;
}
