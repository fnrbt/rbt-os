#!/usr/bin/env bash
set -euo pipefail
[[ $# == 1 && $1 == /* ]] || { echo 'usage: build.sh ABSOLUTE_CACHE' >&2; exit 2; }
here=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$1"
cd "$1"
export TMPDIR=$PWD
exec 9>.build.lock
flock 9
source_cache=${REACTOS_CACHE:-$PWD/upstream}
mkdir -p "$source_cache"
while read -r hash path; do
    [[ $hash != \# && -n $hash ]] || continue
    if [[ -n ${REACTOS_SOURCE_TREE:-} && ! -f $source_cache/$hash ]]; then
        printf '%s  %s\n' "$hash" "$REACTOS_SOURCE_TREE/$path" | sha256sum -c --status
        cp "$REACTOS_SOURCE_TREE/$path" "$source_cache/$hash"
    fi
    REACTOS_CACHE="$source_cache" bash "$here/../reactos-source.sh" "$path" "$hash" "$PWD/${path##*/}"
done < "$here/sources.sha256"
PYTHONDONTWRITEBYTECODE=1 python3 -s "$here/adapt.py"
clang -target x86_64-pc-windows-msvc -O2 -ffreestanding -fno-stack-protector -fno-strict-aliasing -Wall -Wextra -Werror \
    -I "$PWD" -c "$here/client.c" -o client.obj
clang -target x86_64-pc-windows-msvc -c "$here/syscall.S" -o syscall.obj
