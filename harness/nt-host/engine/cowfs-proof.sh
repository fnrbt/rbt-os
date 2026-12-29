#!/usr/bin/env bash
# cowfs-proof.sh CACHE OUT
# Build one storage probe and three Home catalogs: OUT/seed, OUT/disposable and
# OUT/verify. CACHE is the ReactOS module cache. Dedicate OUT to this proof.
# Any failure withdraws all three catalogs. Then, with a scratch NVMe store:
#   dotnet fsi --define:HOST_TEST scripts/storage/app_disk.fsx apps.raw
#   NT_CATALOG=OUT NT_APP_DISK=apps.raw HOME_RBO=... OS_EFI=... \
#     bash scripts/test_nt_lifecycle.sh storage
# Sequence on that one store:
#   seed        Storage
#   disposable  Neighbor and Fresh Storage, twice
#   verify      Storage
set -euo pipefail
if [[ $# != 2 || $1 == -* || $2 == -* ]]; then
    echo 'usage: cowfs-proof.sh CACHE OUT' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
out=$(realpath -m -- "$2")
withdraw() { rm -f -- "$out"/{seed,disposable,verify}/index; }
withdraw
trap withdraw EXIT
cache=$(realpath -e -- "$1")
# catalog.py runs build.sh from another directory, so pass on an absolute path.
RBT_ENGINE_CACHE=$(realpath -m -- "${RBT_ENGINE_CACHE:-$cache/engine-amd64}")
export RBT_ENGINE_CACHE PATH="$cache/tools/usr/bin:$PATH"

pe=$out/pe
mkdir -p "$pe"
rm -f -- "$pe/cowproof.exe"
REACTOS_MODULE_CACHE="$cache" bash "$here/cowfs_probe.sh" "$pe"

# package FILE ID LABEL ARGS
package() {
    printf '{"id": "org.rbt.%s", "label": "%s", "exe": "cowproof.exe", "args": "%s"}\n' "$2" "$3" "$4" > "$pe/$1.json"
}
for mode in seed disposable verify; do
    package "$mode" storage Storage "$mode"
done
package neighbor neighbor Neighbor disposable

for mode in seed disposable verify; do
    manifests=("$pe/$mode.json")
    if [[ $mode == disposable ]]; then manifests+=("$pe/neighbor.json"); fi
    python3 -B "$here/catalog.py" build "$cache" "$out/$mode" "${manifests[@]}"
done
trap - EXIT
