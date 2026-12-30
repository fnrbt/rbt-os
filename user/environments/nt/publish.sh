#!/usr/bin/env bash
# Usage: RBT_NT_CACHE=/abs/cache bash publish.sh OUT
# Publishes the facade DLLs and import libraries listed in OUT/exports.tsv over OUT/rbt_nt.dll.
# Reads the cache, writes only to OUT, and installs nothing.
set -euo pipefail
unset CDPATH

die() { printf 'publish.sh: %s\n' "$*" >&2; exit 1; }

[[ $# -eq 1 && $1 == /* && -d $1 ]] || die 'usage: RBT_NT_CACHE=/abs/cache bash publish.sh OUT (absolute directory)'
[[ ${RBT_NT_CACHE:-} == /* ]] || die 'RBT_NT_CACHE must be an absolute path'
[[ -e $RBT_NT_CACHE/pefile.whl ]] || die "missing $RBT_NT_CACHE/pefile.whl"
for tool in x86_64-w64-mingw32-dlltool x86_64-w64-mingw32-as lld-link; do
  command -v "$tool" >/dev/null || die "missing tool: $tool"
done

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
export LC_ALL=C PYTHONPATH="$RBT_NT_CACHE/pefile.whl"
exec /usr/bin/python3 -B "$here/publish.py" "$1" "$RBT_NT_CACHE"
