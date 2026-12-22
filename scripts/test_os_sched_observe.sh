#!/usr/bin/env bash
# B_PINS='efi qemu nonative' tools/build/b run bash scripts/test_os_sched_observe.sh
set -euo pipefail
export LC_ALL=C
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
: "${B_PIN_DIR:?run this test under tools/build/b run}"
qemu=${QEMU_BIN:-$R/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
source "$R/scripts/hostfiles.sh"
source "$R/scripts/rbt_stress_efi.sh"
work=$(mktemp -d "$B_PIN_DIR/sched-observe.XXXXXX")
vm=
cleanup() {
    if [[ -n $vm ]]; then
        kill "$vm" 2>/dev/null || true
        wait "$vm" 2>/dev/null || true
    fi
    rm -rf "$work"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

mkdir -p "$work/esp/EFI/BOOT"
rbt_stress_efi "$R" "$work" "$R/os" scripts/rbt_sched_observe.fs 'bootAPs ()' 'RbtSchedObserve.start (smpCpusOnline - 1)'
limit=30
"$R/tools/build/b" vm hold --pid "$BASHPID" --weight 4 --mem 1024 --max "$((limit + 5))" --tag sched-observe
coproc VM {
    exec "$qemu" -machine q35 -accel tcg,thread=multi -m 1024 -smp 4 \
        -display none -vga none -monitor none -net none -serial stdio -no-reboot \
        -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
        -drive "format=raw,file=fat:rw:$work/esp" 2>"$work/qemu.log"
}
vm=$VM_PID
exec {serial}<&"${VM[0]}"
end=$((SECONDS + limit))
while (( (left = end - SECONDS) > 0 )) && IFS= read -r -t "$left" -u "$serial" line; do
    line=${line//$'\r'/}
    printf '%s\n' "$line" >>"$work/serial.log"
    if [[ $line =~ $stress_panic ]]; then break; fi
    if [[ $line = '[SCHED-TEST] PASS affinity, admission, budget, fairness, and slot reuse' ]]; then
        printf '%s\n' "$line"
        exit 0
    fi
done
tail -40 "$work/serial.log" 2>/dev/null || true
tail -10 "$work/qemu.log" >&2
echo 'FAIL: native SMP scheduler observability' >&2
exit 1
