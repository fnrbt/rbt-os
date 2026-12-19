#!/bin/bash
# tools/hostbuild/check_raw_parity.sh [RAW_FS] [HOST_RAW_FS]
# Host-build parity for module Raw (RB6; main 12-16): every public top-level name os/raw.fs defines (any
# #if branch) must also be defined by the host build's Raw (tools/hostbuild/layer/Raw.fs), or layer files
# that call it stop compiling on the host. Run from the repo root by scripts/check_hw_abstraction.sh,
# so a set that adds a raw.fs function without its host stub fails its own selftest.
# Exit 0 = parity (or no os/raw.fs yet), 1 = names missing (listed, with the fix).
set -euo pipefail
RAW=${1:-os/raw.fs}; HOST=${2:-tools/hostbuild/layer/Raw.fs}
[ -f "$RAW" ] || { echo "raw parity: no $RAW (pre-layer tree): skipped"; exit 0; }
[ -f "$HOST" ] || { echo "FAIL raw parity: $HOST is missing"; exit 1; }
# public = a top-level let/and that is not private/internal; lyr* names are layer internals (also public here)
pubnames() {
  grep -hE "^(let|and) " "$1" | grep -vE "^(let|and) (mutable |rec |inline )*(private|internal) " \
    | sed -E "s/^(let|and) (mutable |rec |inline )*([A-Za-z_][A-Za-z0-9_']*).*/\3/" | sort -u
}
miss=$(comm -23 <(pubnames "$RAW") <(pubnames "$HOST") | tr '\n' ' ')
if [ -n "$miss" ]; then
  echo "FAIL raw parity: $HOST lacks $RAW name(s): $miss"
  echo "  fix: add a host version of each to $HOST (over HostMem/HostIrq/VirtualClock, or raise HostFault"
  echo "  via 'unsupported' if the host does not model it), in the same set that adds it to $RAW"
  exit 1
fi
echo "raw parity: $(pubnames "$RAW" | wc -l) os/raw.fs name(s), all in $HOST"
