#!/usr/bin/env bash
# Claimed test (track RB4, rbt switch W4): the pinned rbt compiler ($RBTC,
# exported by b from tools/build/rbt.pin) compiles tools/osimg/test/fib.fs in
# kernel mode (OUT.rbo + OUT.kernel.rbo + OUT.runtime.rbo: the program, the
# kernel stubs and rbt's runtime with rt_kernel_start), tools/osimg links the
# three into BOOTX64.EFI, and it boots on OVMF (q35, TCG, headless):
# COM1 must show "rbt: fib 6765" with no fault. Unlike test_osimg.sh (fixed
# fixture + osimg's stand-in runtime), this tracks the pinned compiler and
# its real runtime. Fails loudly, never skips.
# Env: TIMEOUT (60 s), WORKDIR, QEMU_BIN, OVMF_CODE, KEEP=1.
set -u
ROOT=${ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}
source "$ROOT/scripts/hostfiles.sh"   # pinned OVMF under tools/build/b
W=${WORKDIR:-$ROOT/models/gpu/runs/test-osimg-rbtc-$(date +%m%d-%H%M%S)-$$}
TIMEOUT=${TIMEOUT:-60}
rm -rf "$W"; mkdir -p "$W"
fail() { echo "FAIL: $*"; exit 1; }
[ -n "${RBTC:-}" ] || { echo "EFI BUILD FAILED"; fail "RBTC not set (b exports it when tools/build/rbt.pin exists)"; }
[ -x "$RBTC" ] || { echo "EFI BUILD FAILED"; fail "RBTC=$RBTC is not executable"; }

# osimg: local build slot only (a pool build copies back only into shipped dirs)
DN="$ROOT/tools/build/dn"; [[ -x $DN ]] || DN=dotnet
B_REMOTE_BUILD_AFTER=999999 "$DN" build "$ROOT/tools/osimg/osimg.fsproj" -c Release --artifacts-path "$W/art" \
    -nodeReuse:false > "$W/build.log" 2>&1 \
    || { grep -E "error" "$W/build.log" | head -20; echo "EFI BUILD FAILED"; fail "osimg build"; }
OSIMG=(dotnet "$W/art/bin/osimg/release/osimg.dll")
[[ -f ${OSIMG[1]} ]] || { echo "EFI BUILD FAILED"; fail "osimg.dll missing"; }

# compile + link
"$RBTC" --kernel -o "$W/k.rbo" --entry main "$ROOT/tools/osimg/test/fib.fs" > "$W/rbtc.log" 2>&1 \
    || { tail -20 "$W/rbtc.log"; echo "EFI BUILD FAILED"; fail "rbtc --kernel"; }
for f in k.rbo k.kernel.rbo k.runtime.rbo; do
    [[ -s $W/$f ]] || { cat "$W/rbtc.log"; echo "EFI BUILD FAILED"; fail "rbtc wrote no $f"; }
done
EFI=$W/esp/EFI/BOOT/BOOTX64.EFI
mkdir -p "$(dirname "$EFI")"
"${OSIMG[@]}" link -o "$EFI" --map "$W/image.map" "$W/k.rbo" "$W/k.kernel.rbo" "$W/k.runtime.rbo" > "$W/link.log" 2>&1 \
    || { cat "$W/link.log"; echo "EFI BUILD FAILED"; fail "osimg link"; }
[[ -s $EFI ]] || { echo "EFI BUILD FAILED"; fail "no EFI"; }
echo "EFI: $EFI sha256=$(sha256sum "$EFI" | cut -c1-16) built=$(stat -c %Y "$EFI")"
cat "$W/link.log"

# boot
QEMU=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
[[ -x $QEMU || ! -x $ROOT/tools/build/b ]] || QEMU=$("$ROOT/tools/build/b" path qemu 2>/dev/null | tail -1)
[[ -x $QEMU ]] || fail "no QEMU ($QEMU)"
[[ -f $OVMF_CODE ]] || fail "no OVMF ($OVMF_CODE)"
if [[ -x $ROOT/tools/build/b ]]; then
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --mem 512 --max $((TIMEOUT + 30)) --tag "test-osimg-rbtc" || true
fi
LOG=$W/serial.log; : > "$LOG"
"$QEMU" -machine q35 -m 256 -smp 1 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$W/esp" \
    -display none -vga none -monitor none -no-reboot -net none \
    -serial "file:$LOG" 2> "$W/qemu-stderr.log" &
QP=$!
BAD='panic|PANIC|FAIL|fault|#(GP|PF|UD|DF)|exception'
ok=""
for ((i = 0; i < TIMEOUT * 2; i++)); do
    if grep -aq "rbt: fib 6765" "$LOG"; then sleep 2; ok=1; break; fi
    grep -aqE "$BAD" "$LOG" && break
    kill -0 $QP 2> /dev/null || break
    sleep 0.5
done
kill $QP 2> /dev/null; wait $QP 2> /dev/null
echo "--- COM1:"; tr -d '\r' < "$LOG" | sed 's/\x1b\[[0-9;?]*[a-zA-Z]//g' | grep -av "^BdsDxe\|^$" | tail -20
[[ -n $ok ]] || { tail -3 "$W/qemu-stderr.log"; fail "no 'rbt: fib 6765' on COM1 ($W)"; }
grep -aqE "$BAD" "$LOG" && fail "fault/panic text on COM1 ($W)"
echo "PASS: pinned rbtc --kernel image (program + kernel + runtime) boots on OVMF via osimg"
[[ ${KEEP:-0} = 1 ]] || rm -rf "$W"
