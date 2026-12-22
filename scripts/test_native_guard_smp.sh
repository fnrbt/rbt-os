#!/usr/bin/env bash
# Run under tools/build/b run with OS_EFI set to the explicitly selected image.
# The guard test deliberately halts in #PF after exercising remote TLB eviction.
set -euo pipefail
ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
: "${OS_EFI:?set OS_EFI to the native EFI under test}"
: "${WORKDIR:?set WORKDIR to a unique absolute run directory}"
[[ $OS_EFI = /* && $WORKDIR = /* && -s $OS_EFI ]] || { echo 'FAIL: absolute OS_EFI and WORKDIR required' >&2; exit 2; }
source "$ROOT/scripts/hostfiles.sh"
QEMU=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
[[ -x $QEMU && -f $OVMF_CODE ]] || { echo 'FAIL: missing pinned QEMU or OVMF' >&2; exit 2; }
mkdir -p "$WORKDIR/esp/EFI/BOOT"
cp "$OS_EFI" "$WORKDIR/esp/EFI/BOOT/BOOTX64.EFI"
sha256sum "$OS_EFI" "$WORKDIR/esp/EFI/BOOT/BOOTX64.EFI"
cmp -s "$OS_EFI" "$WORKDIR/esp/EFI/BOOT/BOOTX64.EFI"
LOG=$WORKDIR/serial.log
: > "$LOG"
"$ROOT/tools/build/b" vm hold --pid "$BASHPID" --weight 2 --mem 1024 --max 180 --tag guard-smp
"$QEMU" -machine q35 -m 1024 -smp 2 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$WORKDIR/esp" \
    -fw_cfg name=opt/fsc/guardtest,string=1 \
    -display none -monitor none -serial "file:$LOG" -no-reboot -net none \
    2>"$WORKDIR/qemu.stderr" &
qp=$!
trap 'kill "$qp" 2>/dev/null || :; wait "$qp" 2>/dev/null || :' EXIT
end=$((SECONDS + 120))
while (( SECONDS < end )); do
    grep -aqE 'CR2=0x|\[GUARDTEST\] (FAIL|rendezvous timeout)|KERNEL PANIC' "$LOG" && break
    kill -0 "$qp" 2>/dev/null || { echo 'FAIL: QEMU exited before guard fault'; exit 1; }
    sleep 0.5
done
tr -d '\r' < "$LOG" > "$WORKDIR/clean.log"
log=$WORKDIR/clean.log
addr=$(sed -n 's/.*\[GUARDTEST\] primed and restored on AP; fault address=\(0x[0-9a-f]*\).*/\1/p' "$log" | head -1)
[[ -n $addr ]] || { echo 'FAIL: no AP prime/restore marker'; exit 1; }
grep -aq '\[PANIC\] #PF (vector 14)' "$log" || { echo 'FAIL: no guard page fault'; exit 1; }
grep -aq "CR2=$addr " "$log" || { echo "FAIL: CR2 did not match $addr"; exit 1; }
if grep -aq '\[GUARDTEST\] FAIL\|\[GUARDTEST\] rendezvous timeout' "$log"; then
    echo 'FAIL: guard test reported failure'; exit 1
fi
echo "PASS: AP cached stack guard faults at $addr after restore and shootdown"
