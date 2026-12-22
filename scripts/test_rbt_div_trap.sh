#!/usr/bin/env bash
# Claimed test (track RB2): an uncaught F# exception in a native proc is an OS panic, never a
# silent value, through the real OS exception path under rbt: stubs.fs excStubInstall/excStubsInstall
# and rt.fs onCpuException (RB3.5/RB3.9), with procs from rt.fs spawnWith.
#
# The pinned rbtc ($RBTC; rbt fsc-os 4191659f+, CHANGES #54: x / 0 throws, an uncaught AOT throw is
# ud2) compiles the layer files (rbt_prelude rc_attrs units raw addr time hw stubs rt_str rt_boot
# mem base page rt) + scripts/rbt_div_trap_main.fs in kernel mode;
# tools/osimg links it; it boots on OVMF (q35, TCG, headless). COM1 must show, in order:
#   - the control proc ctlproc (z = 1) returning "1000 / 1 = 1000", no panic;
#   - rt's "[PANIC] #UD (vector 6) err=0x... rip=0x... in proc divproc (pid N)" for divproc's x / 0.
# Fails if the division returned, if anything panics before the control's quotient, if another
# vector fires or if there is more than one panic. The full-EFI companion
# test_rbt_usermode.sh checks isolation and continued scheduling after #DE.
# Env: TIMEOUT (60 s), WORKDIR, QEMU_BIN, OVMF_CODE, KEEP=1.
set -u
ROOT=${ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}
W=${WORKDIR:-$ROOT/models/gpu/runs/test-rbt-div-trap-$(date +%m%d-%H%M%S)-$$}
TIMEOUT=${TIMEOUT:-60}
rm -rf "$W"; mkdir -p "$W"
fail() { echo "FAIL: $*"; exit 1; }
bash "$ROOT/scripts/build_rbt_kernel.sh" "$W" trap || exit $?
EFI=$W/esp/EFI/BOOT/BOOTX64.EFI

QEMU=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
[[ -x $QEMU || ! -x $ROOT/tools/build/b ]] || QEMU=$("$ROOT/tools/build/b" path qemu 2>/dev/null | tail -1)
[[ -x $QEMU ]] || fail "no QEMU ($QEMU)"
source "$ROOT/scripts/hostfiles.sh" || fail "host files unavailable"
[[ -f $OVMF_CODE ]] || fail "no OVMF ($OVMF_CODE)"
if [[ -x $ROOT/tools/build/b ]]; then
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --mem 512 --max $((TIMEOUT + 30)) --tag "rbt-div-trap-s2boot" || exit $?
fi
LOG=$W/serial.log; : > "$LOG"
"$QEMU" -machine q35 -m 256 -smp 1 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$W/esp" \
    -display none -vga none -monitor none -no-reboot -net none \
    -serial "file:$LOG" 2> "$W/qemu-stderr.log" &
QP=$!
for ((i = 0; i < TIMEOUT * 2; i++)); do
    grep -aqE "\[PANIC\]|\[DIVTRAP\] FAIL" "$LOG" && { sleep 1; break; }
    kill -0 $QP 2> /dev/null || break
    sleep 0.5
done
kill $QP 2> /dev/null; wait $QP 2> /dev/null
OUT=$W/com1.txt
tr -d '\r' < "$LOG" | sed 's/\x1b\[[0-9;?]*[a-zA-Z]//g' | grep -aE "^\[(DIVTRAP|PANIC)\]" > "$OUT"
echo "--- COM1 ([DIVTRAP]/[PANIC] lines):"; cat "$OUT"
lineOf() { grep -anE "$1" "$OUT" | head -1 | cut -d: -f1; }
CTL=$(lineOf '^\[DIVTRAP\] control: ctlproc 1000 / 1 = 1000$')
PAN=$(lineOf '^\[PANIC\] ')
UD=$(lineOf '^\[PANIC\] #UD \(vector 6\) err=0x[0-9a-f]{16} rip=0x[0-9a-f]{16} in proc divproc \(pid [0-9]+\)$')
f=0
grep -aqFx '[DIVTRAP] timer queue and backpressure OK' "$OUT" \
    || { echo "FAIL: native deadline cancellation or sender wake"; f=1; }
grep -aqFx '[DIVTRAP] IPC: ring IRQ deadline serial reuse OK' "$OUT" \
    || { echo "FAIL: native IPC scheduler"; f=1; }
grep -aqFx '[DIVTRAP] lifecycle: GC resume isolation adoption exit reclaim OK' "$OUT" \
    || { echo "FAIL: native process lifecycle"; f=1; }
grep -aqFx '[DIVTRAP] pressure: native exhaustion, retired stack reclaim and rollback OK' "$OUT" \
    || { echo "FAIL: native allocator pressure"; f=1; }
grep -aqFx '[DIVTRAP] pressure: cache reclaim, cleaner retry, scatter rollback and size bounds OK' "$OUT" \
    || { echo "FAIL: IPC allocator pressure"; f=1; }
grep -aqFx '[DIVTRAP] pressure: cross-heap low-memory collection OK' "$OUT" \
    || { echo "FAIL: IPC pressure notification"; f=1; }
grep -aqFx '[DIVTRAP] pressure: 48 MiB contiguous window after mixed retirement OK' "$OUT" \
    || { echo "FAIL: mixed heap/window pressure"; f=1; }
grep -aq "FAIL" "$OUT" && { echo "FAIL: the claim kernel reported a failure"; f=1; }
grep -aqFx '[DIVTRAP] IRQ: independent counts and mask OK' "$OUT" \
    || { echo "FAIL: counted interrupts and INTx mask"; f=1; }
[[ -n $CTL ]] && echo "PASS: control proc (z = 1) returned its quotient, no trap" \
    || { echo "FAIL: no control quotient line (ctlproc 1000 / 1 = 1000)"; f=1; }
[[ -n $CTL && -n $PAN && $PAN -lt $CTL ]] && { echo "FAIL: a panic before the control's quotient"; f=1; }
[[ -n $UD ]] && echo "PASS: divproc's x / 0 is rt's panic naming #UD and the proc (uncaught exception -> ud2 -> excStub -> onCpuException)" \
    || { echo "FAIL: no '[PANIC] #UD (vector 6) ... in proc divproc (pid N)' line from rt.fs onCpuException"; f=1; }
[[ -n $PAN && -n $UD && $PAN -ne $UD ]] && { echo "FAIL: another panic came first"; f=1; }
[[ $(grep -ac "^\[PANIC\]" "$OUT") -le 1 ]] || { echo "FAIL: more than one panic line"; f=1; }
if [[ ${RBT_S4:-0} = 1 ]]; then
    WORKDIR="$W/isolated" bash "$ROOT/scripts/test_rbt_usermode.sh" || f=1
fi
[[ $f = 0 ]] || { tail -3 "$W/qemu-stderr.log"; fail "rbt div-trap boot ($W)"; }
echo "PASS: test_rbt_div_trap"
[[ ${KEEP:-0} = 1 ]] || rm -rf "$W"
