#!/usr/bin/env bash
# Claimed wave test for QEMU sets (track Q): builds this tree's QEMU through b,
# then runs the device smokes serially, each in a b vm slot.
#   test/gate_smokes.sh           device smokes (GPU, INTx, MSI-X pc/q35, MULTI, platform+GPE, OVMF aux)
#   test/gate_smokes.sh rr        record a smoke under FSC_RR=record (pc and q35) and
#                                 replay it; fails unless guest output and model logs are IDENTICAL
set -u
ROOT=$(cd "$(dirname "$0")/../../.." && pwd)
Q=$ROOT/fakegpu/qemu
BIN=$("$ROOT/tools/build/b" path qemu | tail -1) || { echo "b path qemu failed"; exit 1; }
export QPREFIX=${BIN%/bin/qemu-system-x86_64}
"$QPREFIX/bin/qemu-system-x86_64" -device help 2>&1 | grep -q '"fsc-platform-model"' || { echo "no fsc-platform-model in $BIN"; exit 1; }
stamp=$(printf %04x $((RANDOM)))   # short: monitor socket paths must stay < 108 bytes
fail=0
smoke() {  # name VAR=val...
    local n=g$stamp-$1; shift
    "$ROOT/tools/build/b" vm --weight 1 -- env "$@" NAME="$n" TIMEOUT=400 "$Q/smoke.sh" >/dev/null 2>&1
    local rc=$?
    echo "$n rc=$rc $(head -1 "$ROOT/fakegpu/runs/Q-$n/result.txt" 2>/dev/null)"
    [ $rc = 0 ] || fail=1
    LAST=$ROOT/fakegpu/runs/Q-$n
}
if [ "${1:-}" = rr ]; then
    for m in pc q35; do
        smoke rr-$m FSC_RR=record MACHINE=$m "QEMU_EXTRA=-icount shift=1,sleep=off"
        ls "$LAST"/rr-*/manifest.json >/dev/null 2>&1 || { echo "no recording in $LAST"; fail=1; continue; }
        "$ROOT/tools/build/b" vm --weight 1 -- "$QPREFIX/libexec/fsc-rr" replay "$LAST" 2>&1 | grep -a "replay rc\|IDENTICAL\|DIFFERENT"
        [ "${PIPESTATUS[0]}" = 0 ] || { echo "replay of $LAST failed"; fail=1; }
        rm -rf "$LAST"/rr-*
    done
else
    smoke gpu END=sysrq-b
    smoke intx APPEND=pci=nomsi
    smoke msix-pc MSIX=1
    smoke msix-q35 MSIX=1 MACHINE=q35
    smoke multi-q35 MULTI=1 MACHINE=q35
    smoke plat-q35 PLATFORM=1 MACHINE=q35 GPE=0x16
    smoke aux-ovmf MSIX=1 MACHINE=q35 FW=ovmf
fi
[ $fail = 0 ] && echo "gate_smokes: PASS" || echo "gate_smokes: FAIL"
exit $fail
