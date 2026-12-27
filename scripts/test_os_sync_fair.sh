#!/usr/bin/env bash
# Boot the native EFI with the synchog pair on the same CPU: BSP with one
# vCPU, last AP with four. Also exercise timerless remote wakeups on two
# CPUs. Set SMP=1 or SMP=4 for fairness alone, IDLE_ONLY=1 for idle alone.
set -euo pipefail
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
if [[ -z ${B_PIN_DIR:-} ]]; then
    cd "$R"
    exec env B_PINS='efi nonative' "$R/tools/build/b" run bash scripts/test_os_sync_fair.sh
fi
[[ ${B_PIN_EFI_COMPILER:-} = rbt && -s ${B_PIN_EFI:-} ]] || {
    echo 'FAIL: require a pinned native EFI' >&2; exit 1;
}
source "$R/scripts/hostfiles.sh"
limit=${TIMEOUT:-30}
work=$(mktemp -d "${B_PIN_DIR}/sync-fair.XXXXXX")
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/esp/EFI/BOOT"
cp "$B_PIN_EFI" "$work/esp/EFI/BOOT/BOOTX64.EFI"

one_boot() (
    local smp=$1 line seconds start=0 dispatch=0 pass=0 expected_cpu=$(($1 - 1))
    local probe=${2:-synchog}
    local log="$work/$probe-$smp.log"
    local qemu="${QEMU_BIN:-qemu-system-x86_64}"
    cp "$OVMF_VARS" "$work/vars.fd"
    chmod u+w "$work/vars.fd"
    "$R/tools/build/b" vm hold --pid "$BASHPID" --weight "$smp" --mem 1024 --max "$limit" --tag "$probe smp=$smp"
    coproc VM {
        exec "$qemu" -machine q35 -smp "$smp" -m 1024 -display none -monitor none -net none \
            -serial stdio -no-reboot \
            -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
            -drive "if=pflash,format=raw,file=$work/vars.fd" \
            -drive "format=raw,file=fat:rw:$work/esp" \
            -fw_cfg "name=opt/fsc/$probe,string=1" 2>"$work/qemu-$smp.log"
    }
    local pid=$VM_PID
    trap 'kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true' EXIT
    exec {serial}<&"${VM[0]}"
    local end=$((SECONDS + limit))
    while (( (seconds = end - SECONDS) > 0 )) && IFS= read -r -t "$seconds" -u "$serial" line; do
        line=${line//$'\r'/}
        printf '%s\n' "$line" >>"$log"
        case "$line" in
            *'KERNEL PANIC'*|*'*** system halted'*) break ;;
            *'[IDLE] PASS quiet spawn ring IRQ deadline'*)
                [[ $probe == idle-test ]] || break
                echo "$line"
                return 0 ;;
            *'[HOG] hog pid='*" cpu=$expected_cpu") start=1 ;;
            *'[RBT] dispatch'*) dispatch=1 ;;
            *'[HOG] PASS victim ran 3 rounds'*) pass=1 ;;
        esac
        if [[ $probe == synchog ]] && (( start && dispatch && pass )); then
            grep -aF '[HOG]' "$log"
            echo "PASS: native sync fairness with $smp vCPU(s)"
            return 0
        fi
    done
    if [[ -s $log ]]; then tail -40 "$log"; fi
    if [[ -s $work/qemu-$smp.log ]]; then tail -10 "$work/qemu-$smp.log"; fi
    echo "FAIL: $probe with $smp vCPU(s)" >&2
    return 1
)

if [[ ${IDLE_ONLY:-0} == 1 ]]; then
    one_boot 2 idle-test
elif [[ -n ${SMP:-} ]]; then
    one_boot "$SMP"
else
    one_boot 1
    one_boot 4
    one_boot 2 idle-test
fi
