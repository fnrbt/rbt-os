#!/bin/bash
# tools/fw/fetch.sh [NAME...] : GPU firmware from linux-firmware at a pinned
# tag, sha256-checked, cached in $ROOT/.cache/fw/<tag>/ (never in git).
# Prints the cache directory.  NAMEs are paths like i915/adlp_guc_70.bin;
# default: everything in the pin list.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
FW_TAG=20250109
URL="https://git.kernel.org/pub/scm/linux/kernel/git/firmware/linux-firmware.git/plain"
declare -A PIN=(
  [i915/adlp_guc_70.bin]=adcc89105d3d586d86edce4e6fe57fdde7e159cf60f87dd7c6bd4a989adde48d
  [i915/tgl_huc.bin]=dbb1316bac13a76427ffa7827e52b5b9affe8a4cadd23dc22e2a54e35c53bdad
  [i915/dg2_guc_70.bin]=0cb739956da1933dbfccae085cc5d932e920dc95cec91719df15952ae0c19293
)
DIR="$ROOT/.cache/fw/$FW_TAG"
names=("$@"); [[ ${#names[@]} -gt 0 ]] || names=("${!PIN[@]}")
for n in "${names[@]}"; do
    want=${PIN[$n]:-}
    [[ -n $want ]] || { echo "fetch.sh: $n is not pinned" >&2; exit 2; }
    f="$DIR/$n"
    if [[ ! -s $f ]] || [[ $(sha256sum "$f" | cut -d' ' -f1) != "$want" ]]; then
        mkdir -p "$(dirname "$f")"
        tmp="$f.part.$$"
        curl -fsS -m 120 -o "$tmp" "$URL/$n?h=$FW_TAG" || { rm -f "$tmp"; echo "fetch.sh: download of $n failed" >&2; exit 1; }
        got=$(sha256sum "$tmp" | cut -d' ' -f1)
        [[ $got = "$want" ]] || { rm -f "$tmp"; echo "fetch.sh: $n sha256 $got != pinned $want" >&2; exit 1; }
        mv "$tmp" "$f"
    fi
done
echo "$DIR"
