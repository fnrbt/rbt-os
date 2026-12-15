#!/usr/bin/env bash
# Claimed wave test for QEMU sets (track Q): builds this tree's QEMU through b,
# then runs the device smokes serially, each in a b vm slot.
#   test/gate_smokes.sh           device smokes (GPU, INTx, MSI-X pc/q35, MULTI, platform+GPE, OVMF aux)
#   test/gate_smokes.sh rr        record a smoke under FSC_RR=record (pc and q35) and
#                                 replay it; fails unless guest output and model logs are IDENTICAL
#   test/gate_smokes.sh s2idle    suspend-to-idle with an RTC wake alarm (pc, q35, q35+OVMF,
#                                 q35 -icount sleep=off): the guest must resume (RTC_STS/SCI in S0)
set -u
ROOT=$(cd "$(dirname "$0")/../../.." && pwd)
Q=$ROOT/fakegpu/qemu
BIN=$("$ROOT/tools/build/b" path qemu | tail -1) || { echo "b path qemu failed"; exit 1; }
stamp=$(printf %04x $((RANDOM)))   # short: monitor socket paths must stay < 108 bytes
# private hardlinked copy: b gc may evict the build while we run
export QPREFIX=${TMPDIR:-$ROOT/fakegpu/runs}/fsc-gate-prefix-$stamp
cp -al "${BIN%/bin/qemu-system-x86_64}" "$QPREFIX" || exit 1
trap 'rm -rf "$QPREFIX"' EXIT
"$QPREFIX/bin/qemu-system-x86_64" -device help 2>&1 | grep -q '"fsc-platform-model"' || { echo "no fsc-platform-model in $BIN"; exit 1; }
fail=0
smoke() {  # name VAR=val...
    local n=g$stamp-$1; shift
    "$ROOT/tools/build/b" vm --weight 1 -- env "$@" NAME="$n" TIMEOUT=400 "$Q/smoke.sh" >/dev/null 2>&1
    local rc=$?
    echo "$n rc=$rc $(head -1 "$ROOT/fakegpu/runs/Q-$n/result.txt" 2>/dev/null)"
    [ $rc = 0 ] || fail=1
    LAST=$ROOT/fakegpu/runs/Q-$n
}
S2I='echo s2idle >/sys/power/mem_sleep; echo +3 >/sys/class/rtc/rtc0/wakealarm; echo mem >/sys/power/state; echo "[s2idle] back rc=$?"; dmesg | grep -iE "suspend-to-idle|resume from|PM: suspend exit" | sed "s/^/[s2idle] /"'
if [ "${1:-}" = s2idle ]; then
    for v in "pc|MACHINE=pc" "q35|MACHINE=q35" "q35-ovmf|MACHINE=q35;FW=ovmf" "q35-icount|MACHINE=q35;QEMU_EXTRA=-icount shift=1,sleep=off"; do
        n=${v%%|*}; IFS=';' read -ra kv <<<"${v#*|}"
        smoke s2i-$n "${kv[@]}" "GUEST_CMD=$S2I" TIMEOUT=240
        grep -aq '^\[s2idle\] back rc=0' "$LAST/qemu.log" && grep -aq 'resume from suspend-to-idle\|PM: suspend exit' "$LAST/qemu.log" \
            || { echo "s2i-$n: guest did not resume from s2idle"; fail=1; }
    done
elif [ "${1:-}" = rr ]; then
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
