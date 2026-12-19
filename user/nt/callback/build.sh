#!/usr/bin/env bash
set -euo pipefail
[[ $# == 2 && $1 == /* && $2 == /* ]] || { echo 'usage: build.sh ABSOLUTE_CACHE ABSOLUTE_OUTPUT' >&2; exit 2; }
here=$(cd "$(dirname "$0")" && pwd)
cache=$(realpath -- "$1")
output=$(realpath -m -- "$2")
[[ $output != "$cache" && $output != "$cache/"* ]] || { echo 'output must be outside the upstream cache' >&2; exit 2; }
mkdir -p "$output"
cd "$output"
exec 9>.callback.lock
flock 9
export TMPDIR=$PWD
PYTHONPATH="$cache/pefile.whl" python3 -s -B "$here/compose.py" "$cache"
