#!/usr/bin/env bash
# Claimed wave test for QEMU sets (track Q): builds this tree's QEMU through b,
# then runs the device smokes serially, each in a b vm slot.
#   test/gate_smokes.sh           device smokes (GPU, INTx, MSI-X pc/q35, MULTI incl. draft 10 host bridge /
#                                 stolen / aux-gsi1, MULTI under TCG for the PKG C-state MSRs, platform+GPE, OVMF aux)
#   test/gate_smokes.sh regressions  bounded IDE replay, xHCI restart, RTC fixed event
#   test/gate_smokes.sh rr        record a smoke under FSC_RR=record (pc and q35) and
#                                 replay it; fails unless guest output and model logs are IDENTICAL
#   test/gate_smokes.sh s2idle    suspend-to-idle with an RTC wake alarm (pc, q35, q35+OVMF,
#                                 q35 -icount sleep=off): the guest must resume (RTC_STS/SCI in S0)
#   test/gate_smokes.sh hda       PCH HD Audio: intel-hda-adl (00:1f.3) + hda-realtek-alc codec 0:
#                                 STATESTS after CRST#, VENDOR_ID 0x10ec0256 via the immediate
#                                 command interface, STATESTS kept across link reset (cAVS)
#   test/gate_smokes.sh dgpu      draft 9 LMEM + Resizable BAR (stub, LMEM on BAR2 as DG2): SeaBIOS
#                                 root bus 1G, SeaBIOS root port 8G, OVMF root port 1G; sysfs resize,
#                                 CPU<->model LMEM through the BAR, discard, all-ones tail
set -u
ROOT=$(cd "$(dirname "$0")/../../../.." && pwd)
Q=$ROOT/models/gpu/qemu
BIN=$("$ROOT/tools/build/b" path qemu | tail -1) || { echo "b path qemu failed"; exit 1; }
stamp=$(printf %04x $((RANDOM)))   # short: monitor socket paths must stay < 108 bytes
# private hardlinked copy: b gc may evict the build while we run
export QPREFIX=${TMPDIR:-$ROOT/models/gpu/runs}/fsc-gate-prefix-$stamp
cp -al "${BIN%/bin/qemu-system-x86_64}" "$QPREFIX" || exit 1
trap 'rm -rf "$QPREFIX"' EXIT
"$QPREFIX/bin/qemu-system-x86_64" -device help 2>&1 | grep -q '"fsc-platform-model"' || { echo "no fsc-platform-model in $BIN"; exit 1; }
fail=0
smoke() {  # name VAR=val...
    local n=g$stamp-$1; shift
    "$ROOT/tools/build/b" vm --weight 1 -- env "$@" NAME="$n" TIMEOUT=400 "$Q/smoke.sh" >/dev/null 2>&1
    local rc=$?
    echo "$n rc=$rc $(head -1 "$ROOT/models/gpu/runs/Q-$n/result.txt" 2>/dev/null)"
    [ $rc = 0 ] || fail=1
    LAST=$ROOT/models/gpu/runs/Q-$n
}
S2I='echo s2idle >/sys/power/mem_sleep; echo +3 >/sys/class/rtc/rtc0/wakealarm; echo mem >/sys/power/state; echo "[s2idle] back rc=$?"; dmesg | grep -iE "suspend-to-idle|resume from|PM: suspend exit" | sed "s/^/[s2idle] /"'
HDA='d=/sys/bus/pci/devices/0000:00:1f.3; echo "[hda] id $(cat $d/vendor):$(cat $d/device)"; echo 1 >$d/enable; b=$(( $(cut -d" " -f1 $d/resource | head -1) )); r() { devmem $((b+$1)) $2; }; w() { devmem $((b+$1)) $2 $3; }; w 8 32 1; sleep 1; echo "[hda] statests $(r 14 16)"; w 0x68 16 2; w 0x60 32 0x000f0000; w 0x68 16 1; sleep 1; echo "[hda] vendor $(r 0x64 32) icis $(r 0x68 16)"; w 0xc 16 1; w 8 32 0; sleep 1; echo "[hda] reset statests $(r 14 16) wakeen $(r 0xc 16)"'
if [ "${1:-}" = regressions ]; then
    "$ROOT/tools/build/b" vm --weight 1 -- python3 -I "$Q/test/qemu_regressions.py" \
        "$QPREFIX/bin/qemu-system-x86_64" --helper "$QPREFIX/libexec/fsc-rr" || fail=1
elif [ "${1:-}" = s2idle ]; then
    for v in "pc|MACHINE=pc" "q35|MACHINE=q35" "q35-ovmf|MACHINE=q35;FW=ovmf" "q35-icount|MACHINE=q35;ACCEL=tcg;QEMU_EXTRA=-icount shift=1,sleep=off"; do
        n=${v%%|*}; IFS=';' read -ra kv <<<"${v#*|}"
        smoke s2i-$n "${kv[@]}" "GUEST_CMD=$S2I" TIMEOUT=240
        grep -aq '^\[s2idle\] back rc=0' "$LAST/qemu.log" && grep -aq 'resume from suspend-to-idle\|PM: suspend exit' "$LAST/qemu.log" \
            || { echo "s2i-$n: guest did not resume from s2idle"; fail=1; }
    done
elif [ "${1:-}" = hda ]; then
    smoke hda MACHINE=q35 "QEMU_EXTRA=-machine smbus-function=4 -device intel-hda-adl,id=hda0,addr=1f.3 -device hda-realtek-alc,bus=hda0.0,cad=0" "GUEST_CMD=$HDA"
    H=$(grep -a '^\[hda\]' "$LAST/qemu.log" | tr -d '\r'); echo "$H"   # serial: CRLF
    grep -q '^\[hda\] statests 0x0*1$' <<<"$H" && grep -iq '^\[hda\] vendor 0x10ec0256 ' <<<"$H" \
        && grep -q '^\[hda\] reset statests 0x0*1 wakeen 0x0*1$' <<<"$H" \
        || { echo "hda: controller/codec checks failed"; fail=1; }
elif [ "${1:-}" = dgpu ]; then
    for v in "sb-root|RP=0" "sb-rp8g|REBAR_TO=13" "ov-rp1g|FW=ovmf"; do
        n=${v%%|*}; IFS=';' read -ra kv <<<"${v#*|}"
        smoke dgpu-$n DGPU=1 "${kv[@]}"
        grep -a 'fsc_msix_smoke: lmem\|\[rebar\] resize' "$LAST/qemu.log" | tr -d '\r' | cut -c1-160
    done
elif [ "${1:-}" = rr ]; then
    for m in pc q35; do
        smoke rr-$m FSC_RR=record FSC_RR_HOME="$QPREFIX/.rr-$m" MACHINE=$m "QEMU_EXTRA=-icount shift=1,sleep=off"
        ls "$LAST"/rr-*/manifest.json >/dev/null 2>&1 || { echo "no recording in $LAST"; fail=1; continue; }
        "$ROOT/tools/build/b" vm --weight 1 -- timeout 400s "$QPREFIX/libexec/fsc-rr" replay "$LAST" 2>&1 | grep -a "fsc-rr:"
        [ "${PIPESTATUS[0]}" = 0 ] || { echo "replay of $LAST failed; retained recording"; fail=1; continue; }
        rm -rf "$LAST"/rr-*
    done
else
    smoke gpu END=sysrq-b
    smoke intx APPEND=pci=nomsi
    smoke msix-pc MSIX=1
    smoke msix-q35 MSIX=1 MACHINE=q35
    smoke multi-q35 MULTI=1 MACHINE=q35
    smoke multi-tcg MULTI=1 MACHINE=q35 ACCEL=tcg   # PKG C-state MSRs: TCG only
    smoke plat-q35 PLATFORM=1 MACHINE=q35 GPE=0x16
    smoke aux-ovmf MSIX=1 MACHINE=q35 FW=ovmf
fi
[ $fail = 0 ] && echo "gate_smokes: PASS" || echo "gate_smokes: FAIL"
exit $fail
