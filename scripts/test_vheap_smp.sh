#!/usr/bin/env bash
# Virtual process heaps on real page tables: four CPUs demand-fault, collect and
# tear down heaps whose reservations exceed memory (rbt_vheap_smp_main.fs), then a
# process reads the guard page below its heap and must be stopped by the #PF panic.
# Env: TIMEOUT (120 s), WORKDIR, QEMU_BIN, OVMF_CODE, ACCEL (tcg|kvm), KEEP=1;
#   EFI=FILE boots an image already built by build_rbt_kernel.sh OUT vheap.
set -u
ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
W=${WORKDIR:-$(mktemp -d "${TMPDIR:-/tmp}/vheap-smp.XXXXXX")}
TIMEOUT=${TIMEOUT:-120}
fail() { echo "FAIL: $* ($W)"; exit 1; }
mkdir -p "$W/esp/EFI/BOOT"
if [[ -n ${EFI:-} ]]; then cp "$EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI" || exit 1
else bash "$ROOT/scripts/build_rbt_kernel.sh" "$W" vheap || exit 1; fi
source "$ROOT/scripts/hostfiles.sh"
QEMU=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
[[ -x $QEMU ]] || fail "no QEMU ($QEMU)"
if [[ -x $ROOT/tools/build/b && -z ${EFI:-} ]]; then
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --weight 4 --mem 768 --max $((TIMEOUT + 30)) --tag vheap-smp || exit 1
fi
case ${ACCEL:-tcg} in kvm) accel=(-accel kvm -cpu host) ;; *) accel=(-accel tcg,thread=multi) ;; esac
LOG=$W/serial.log; : > "$LOG"
"$QEMU" -machine q35 "${accel[@]}" -m 512 -smp 4 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$W/esp" \
    -display none -vga none -monitor none -no-reboot -net none \
    -serial "file:$LOG" 2> "$W/qemu-stderr.log" &
QP=$!
trap 'kill $QP 2> /dev/null' EXIT
for ((i = 0; i < TIMEOUT * 2; i++)); do
    grep -aqE '\[PANIC\]|PANIC:' "$LOG" && { sleep 1; break; }
    kill -0 $QP 2> /dev/null || break
    sleep 0.5
done
kill $QP 2> /dev/null; wait $QP 2> /dev/null
OUT=$W/com1.txt
tr -d '\r' < "$LOG" | sed 's/\x1b\[[0-9;?]*[a-zA-Z]//g' > "$OUT"
grep -aE 'VHEAP|PANIC|\[SMP\]' "$OUT"
grep -aq '\[VHEAP\] demand paging, collection and reclaim on 4 CPUs OK' "$OUT" || { tail -20 "$OUT" "$W/qemu-stderr.log"; fail "workers"; }
grep -aqE '\[PANIC\] #PF \(vector 14\).* in proc guardproc ' "$OUT" || fail "guard page did not panic"
[[ $(grep -acE '\[PANIC\]|PANIC:|\[VHEAP\] FAIL' "$OUT") = 1 ]] || fail "unexpected panic"
echo "PASS: test_vheap_smp"
[[ ${KEEP:-0} = 1 || -n ${WORKDIR:-} ]] || rm -rf "$W"
