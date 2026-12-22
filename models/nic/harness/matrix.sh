#!/usr/bin/env bash
# Verdict matrix for the I226 model: one run_igc.sh per configuration.
# ONLY="name ..." runs a subset.  Summary -> models/nic/runs/matrix-<ts>.txt
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$H/../../.." && pwd)"
TS=$(date +%Y%m%d-%H%M%S)
OUT="$ROOT/models/nic/runs/matrix-$TS.txt"
run() {  # name env...
    local name=$1; shift
    [[ -z "${ONLY:-}" || " $ONLY " == *" $name "* ]] || return 0
    local r
    r=$(cd "$ROOT" && env -u WORKDIR NAME="m-$TS-$name" "$@" bash "$H/run_igc.sh" 2>&1 | tail -1)
    echo "$name | $* | $r" | tee -a "$OUT"
}
run pc-smp1  MACHINE=pc SMP=1
run pc-smp2  MACHINE=pc SMP=2
run pc-smp4  MACHINE=pc SMP=4
run q35-smp4 MACHINE=q35 SMP=4
run msi      MACHINE=pc SMP=2 MSIX=0
run intx     MACHINE=pc SMP=2 APPEND=pci=nomsi
run q35-intx MACHINE=q35 SMP=2 APPEND=pci=nomsi
run lp1000   MACHINE=pc SMP=2 MODEL_ARGS=--link-speed=1000
run lp100    MACHINE=pc SMP=2 MODEL_ARGS=--link-speed=100
run soak     MACHINE=q35 SMP=4 SOAK_S=300 "TESTS=link net bulk stats soak"
[[ -n "${WORKDIR:-}" && -r "$WORKDIR/pins.txt" ]] && { echo "--- pins ($WORKDIR/pins.txt)"; cat "$WORKDIR/pins.txt"; } >>"$OUT"
echo "summary: $OUT"
