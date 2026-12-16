#!/usr/bin/env bash
# Claimed test (track RB2; TEMPORARY kernel: when RB3's excStubsInstall/onCpuException land, this
# claim runs the real OS path, and scripts/rbt_div_trap.fs goes).
#
# An uncaught F# exception in a native proc is a panic, never a silent value. The pinned rbtc
# ($RBTC, from tools/build/rbt.pin; needs rbt fsc-os 4191659f+, CHANGES #54) compiles
# scripts/rbt_div_trap.fs in kernel mode, and tools/osimg links it. It boots on OVMF (q35, TCG,
# headless). COM1 must show, in order:
#   - the control proc ctlproc (z = 1) returning "1000 / 1 = 1000", with no panic;
#   - "PANIC: #UD (vector 6) rip=... in proc divproc (pid 2) at ud2: uncaught exception" for
#     divproc's x / 0.
# Fails if the division returned, if any other vector fired, or if anything panics before the
# control's quotient. Isolated (ring-3) half: a declared SKIP until S4 (RBT_S4=1 turns it on).
# Env: TIMEOUT (60 s), WORKDIR, QEMU_BIN, OVMF_CODE, KEEP=1.
set -u
ROOT=${ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}
W=${WORKDIR:-$ROOT/fakegpu/runs/test-rbt-div-trap-$(date +%m%d-%H%M%S)-$$}
TIMEOUT=${TIMEOUT:-60}
rm -rf "$W"; mkdir -p "$W"
fail() { echo "FAIL: $*"; exit 1; }
[ -n "${RBTC:-}" ] || { echo "EFI BUILD FAILED"; fail "RBTC not set (b exports it when tools/build/rbt.pin exists)"; }
[ -f "$RBTC" ] || { echo "EFI BUILD FAILED"; fail "RBTC=$RBTC is missing"; }
case "$RBTC" in *.dll) RUN=(dotnet "$RBTC") ;; *) RUN=("$RBTC") ;; esac

# osimg: local build slot only (a pool build copies back only into shipped dirs)
DN="$ROOT/tools/build/dn"; [[ -x $DN ]] || DN=dotnet
B_REMOTE_BUILD_AFTER=999999 "$DN" build "$ROOT/tools/osimg/osimg.fsproj" -c Release --artifacts-path "$W/art" \
    -nodeReuse:false > "$W/build.log" 2>&1 \
    || { grep -E "error" "$W/build.log" | head -20; echo "EFI BUILD FAILED"; fail "osimg build"; }
OSIMG=(dotnet "$W/art/bin/osimg/release/osimg.dll")
[[ -f ${OSIMG[1]} ]] || { echo "EFI BUILD FAILED"; fail "osimg.dll missing"; }

(cd "$W" && "${RUN[@]}" --kernel -o "$W/k.rbo" --entry main "$ROOT/scripts/rbt_div_trap.fs") > "$W/rbtc.log" 2>&1 \
    || { grep -v jit-codegen "$W/rbtc.log" | tail -20; echo "EFI BUILD FAILED"; fail "rbtc --kernel"; }
for f in k.rbo k.kernel.rbo k.runtime.rbo; do
    [[ -s $W/$f ]] || { cat "$W/rbtc.log"; echo "EFI BUILD FAILED"; fail "rbtc wrote no $f"; }
done
EFI=$W/esp/EFI/BOOT/BOOTX64.EFI
mkdir -p "$(dirname "$EFI")"
"${OSIMG[@]}" link -o "$EFI" --map "$W/image.map" "$W/k.rbo" "$W/k.kernel.rbo" "$W/k.runtime.rbo" > "$W/link.log" 2>&1 \
    || { cat "$W/link.log"; echo "EFI BUILD FAILED"; fail "osimg link"; }
echo "EFI: $EFI sha256=$(sha256sum "$EFI" | cut -c1-16) built=$(stat -c %Y "$EFI")"

QEMU=${QEMU_BIN:-$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64}
[[ -x $QEMU || ! -x $ROOT/tools/build/b ]] || QEMU=$("$ROOT/tools/build/b" path qemu 2>/dev/null | tail -1)
[[ -x $QEMU ]] || fail "no QEMU ($QEMU)"
OVMF=${OVMF_CODE:-/usr/share/OVMF/OVMF_CODE_4M.fd}
[[ -f $OVMF ]] || fail "no OVMF ($OVMF)"
if [[ -x $ROOT/tools/build/b ]]; then
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --mem 512 --max $((TIMEOUT + 30)) --tag "rbt-div-trap-s2boot" || true
fi
LOG=$W/serial.log; : > "$LOG"
"$QEMU" -machine q35 -m 256 -smp 1 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF" \
    -drive "format=raw,file=fat:rw:$W/esp" \
    -display none -vga none -monitor none -no-reboot -net none \
    -serial "file:$LOG" 2> "$W/qemu-stderr.log" &
QP=$!
for ((i = 0; i < TIMEOUT * 2; i++)); do
    grep -aqE "\[DIVTRAP\] (PANIC|FAIL)" "$LOG" && { sleep 1; break; }
    kill -0 $QP 2> /dev/null || break
    sleep 0.5
done
kill $QP 2> /dev/null; wait $QP 2> /dev/null
OUT=$W/com1.txt
tr -d '\r' < "$LOG" | sed 's/\x1b\[[0-9;?]*[a-zA-Z]//g' | grep -a "^\[DIVTRAP\]" > "$OUT"
echo "--- COM1 ([DIVTRAP] lines):"; cat "$OUT"
lineOf() { grep -anE "$1" "$OUT" | head -1 | cut -d: -f1; }
CTL=$(lineOf '^\[DIVTRAP\] control: ctlproc 1000 / 1 = 1000$')
PAN=$(lineOf '^\[DIVTRAP\] PANIC: ')
UD=$(lineOf '^\[DIVTRAP\] PANIC: #UD \(vector 6\) rip=0x[0-9a-f]{16} in proc divproc \(pid 2\) at ud2: uncaught exception$')
f=0
grep -aq "FAIL" "$OUT" && { echo "FAIL: the claim kernel reported a failure"; f=1; }
[[ -n $CTL ]] && echo "PASS: control proc (z = 1) returned its quotient, no trap" \
    || { echo "FAIL: no control quotient line (ctlproc 1000 / 1 = 1000)"; f=1; }
[[ -n $CTL && -n $PAN && $PAN -lt $CTL ]] && { echo "FAIL: a panic before the control's quotient"; f=1; }
[[ -n $UD ]] && echo "PASS: divproc's x / 0 is a panic naming #UD and the proc (uncaught exception trap)" \
    || { echo "FAIL: no '#UD ... in proc divproc (pid 2) at ud2' panic line"; f=1; }
[[ -n $PAN && -n $UD && $PAN -ne $UD ]] && { echo "FAIL: another panic came first"; f=1; }
[[ $(grep -ac "PANIC" "$OUT") -le 1 ]] || { echo "FAIL: more than one panic line"; f=1; }
if [[ ${RBT_S4:-0} = 1 ]]; then
    echo "FAIL: RBT_S4=1 but the isolated-proc half is not written yet (kill + scheduler continues)"; f=1
else
    echo "SKIP (declared): isolated (ring-3) proc x / 0 -> proc killed, kernel and scheduler go on. Missing under rbt (S4):" \
         "ring-3 entry (usermode.fs port), SYSCALL stub, TSS/IST, and RB3's onCpuException kill path. RBT_S4=1 turns it on."
fi
[[ $f = 0 ]] || { tail -3 "$W/qemu-stderr.log"; fail "rbt div-trap boot ($W)"; }
echo "PASS: test_rbt_div_trap"
[[ ${KEEP:-0} = 1 ]] || rm -rf "$W"
