#!/usr/bin/env bash
# Read an already built, pinned user/nt/modules cache. Only scratch is written.
set -euo pipefail
[[ $# == 2 && $1 = /* && $2 = /* ]] || {
    echo 'usage: build.sh ABSOLUTE_REACTOS_CACHE ABSOLUTE_SCRATCH' >&2
    exit 2
}
here=$(cd "$(dirname "$0")" && pwd)
export PYTHONPATH="$here/../modules:$1/pefile.whl"
# Do not put csr-image/ ahead of modules/: both have a compose.py.
exec python3 -P -s -B "$here/compose.py" "$@"
