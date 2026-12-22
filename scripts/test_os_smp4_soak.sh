#!/usr/bin/env bash
# Run under tools/build/b run (B_PINS="qemu nonative" suffices).
# CHURN (2..9, default 4) runs twice that many native GC workers on four CPUs.
# SOAK_S (default 600) counts host seconds after every worker has reported.
set -euo pipefail
export LC_ALL=C
R=$(cd "$(dirname "$0")/.." && pwd)
SOAK_S=${SOAK_S:-600}
CHURN=${CHURN:-4}
[[ $SOAK_S =~ ^[1-9][0-9]{0,5}$ && $CHURN =~ ^[2-9]$ ]] || {
    echo 'FAIL: SOAK_S must be a positive duration (up to 999999 s) and CHURN must be 2..9' >&2
    exit 2
}
workers=$((2 * CHURN))
source "$R/scripts/hostfiles.sh"
source "$R/scripts/rbt_stress_efi.sh"
QEMU=${QEMU_BIN:-$R/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
scratch=${WORKDIR:-$R/.cache}
mkdir -p "$scratch"
W=$(mktemp -d "$(realpath "$scratch")/smp4-gc.XXXXXX")
log=$W/serial.log
qemu_pid=
stop_vm() {
    if [[ -n $qemu_pid ]]; then
        kill "$qemu_pid" 2>/dev/null || :
        wait "$qemu_pid" 2>/dev/null || :
        qemu_pid=
    fi
}
cleanup() {
    stop_vm
    rm -rf -- "$W/src" "$W/esp"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
fail() { echo "FAIL: $* (logs: $W)" >&2; exit 1; }

mkdir -p "$W/esp/EFI/BOOT"
"$R/tools/build/b" slot -- bash -eu -o pipefail -c '
    source "$1/scripts/rbt_stress_efi.sh"
    rbt_stress_efi "$@"
' _ "$R" "$W" "$R/os" scripts/rbt_smp_gc_soak.fs 'bootAPs ()' 'RbtSmpGcSoak.start ()' \
    >"$W/build.log" 2>&1 || { tail -20 "$W/build.log"; fail 'native stress image build'; }
sha256sum "$W/esp/EFI/BOOT/BOOTX64.EFI"

boot_s=120
"$R/tools/build/b" vm hold --pid "$BASHPID" --weight 4 --mem 1024 \
    --max "$((boot_s + SOAK_S + 20))" --tag smp4-gc-soak
: >"$log"
"$QEMU" -machine q35 -accel tcg,thread=multi -m 1024 -smp 4 \
    -display none -vga none -monitor none -no-reboot -net none \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$W/esp" -serial "file:$log" \
    -fw_cfg "name=opt/fsc/smp-gc-soak,string=$CHURN" >"$W/qemu.log" 2>&1 &
qemu_pid=$!

check_panic() {
    if grep -aqE "$stress_panic" "$log"; then
        grep -aE -m1 -A8 "$stress_panic" "$log" >&2
        fail 'guest panic'
    fi
}
check_running() {
    check_panic
    kill -0 "$qemu_pid" 2>/dev/null || fail 'QEMU exited early'
}
# Count only increasing native counters from each worker on its assigned CPU.
# Earlier samples set the lower bound but cannot satisfy this checkpoint.
await_reports() {
    local first=$1 limit=$((SECONDS + $2))
    while :; do
        check_running
        if reports=$(awk -v first="$first" -v workers="$workers" '
            { sub(/\r$/, "") }
            /^\[SMP-GC\] worker=[0-9]+ cpu=[0-3] batches=[1-9][0-9]* collections=[1-9][0-9]*$/ {
                id = substr($2, 8) + 0
                cpu = substr($3, 5) + 0
                batch = substr($4, 9) + 0
                gc = substr($5, 13) + 0
                if (id < workers && cpu == id % 4 && batch > batches[id] && gc > collections[id]) {
                    batches[id] = batch
                    collections[id] = gc
                    if (NR >= first) sample[id] = $0
                }
            }
            END {
                for (id = 0; id < workers; id++)
                    if (!(id in sample)) exit 1
                for (id = 0; id < workers; id++) print sample[id]
            }
        ' "$log"); then return; fi
        (( SECONDS < limit )) || fail "$3"
        sleep 1
    done
}

await_reports 1 "$boot_s" 'not all workers started reclaiming'
end=$((SECONDS + SOAK_S))
while :; do
    next=$((SECONDS + 5))
    if (( next > end )); then next=$end; fi
    while (( SECONDS < next )); do
        check_running
        sleep 1
    done
    # Skip a potentially partial last line so every accepted report is fresh.
    await_reports "$(( $(wc -l <"$log") + 2 ))" 10 'not all workers kept reclaiming'
    if (( next == end )); then break; fi
done
check_running
stop_vm
check_panic
printf '%s\n' "$reports"
echo "PASS: smp4 native GC soak (${SOAK_S}s, $workers workers; logs: $W)"
