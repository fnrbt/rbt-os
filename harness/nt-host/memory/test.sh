#!/usr/bin/env bash
set -euo pipefail

if (( $# != 2 )); then
    echo "usage: $0 CACHE WORK" >&2
    exit 2
fi

# The Linux proof does not read or build the ReactOS tree at CACHE.
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
mkdir -p -- "$2"
${CC:-cc} -std=c11 -Wall -Wextra -Werror -O2 "$here/grants.c" -o "$2/grants"
"$2/grants"
