#!/usr/bin/env bash
# Msg handles (track M, M6a). Boot the OS on q35 -smp 4 with a test
# injected after bootAPs: (1) a msg handle round-trips data, a released
# handle goes stale (msgValid 0, msgAt 0, [MSGCAP] logged), a reused slot
# gets a new handle; out-of-range msgAt is refused; (2) 500 msgs cross a
# ring from proc A to proc B (B checks the payload and releases); (3) no
# handle leaks: the live count returns to its starting value.
# PASS: "[MSGCAP-T] rt=1 stale=1 reuse=1 range=1 ringh=1 xproc=500 bad=0 leak=0".
# Env: MCC_ROOT, MCC_OS (os/ source dir), MCC_DIR, SMP (4), TMO (300), QEMU,
# MCC_KVM=1 (run under local KVM: b vm --kvm).
set -uo pipefail
R=${MCC_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}
source "$R/scripts/hostfiles.sh"
source "$R/scripts/rbt_stress_efi.sh"
N=${SMP:-4}; TMO=${TMO:-300}
W=${MCC_DIR:-$R/.cache/msgcap_check/$$}
rm -rf "$W"; mkdir -p "$W/tmp" "$W/esp/EFI/BOOT"
trap 'rm -rf "$W/src" "$W/tmp" "$W/esp"' EXIT
export TMPDIR=$W/tmp
rbt_stress_efi "$R" "$W" "${MCC_OS:-$R/os}" \
    scripts/rbt_msgcap_check.fs '        let observers = [| consoleObserver; hvObserver |]' \
    '        let observers = RbtMsgcapCheck.extend observers' >"$W/build.log" 2>&1 \
    || { tail -20 "$W/build.log"; echo "MCC FAIL build"; exit 1; }
Q=${QEMU:-${QEMU_BIN:-$("$R/tools/build/b" path qemu | tail -1)}}
KV=(); KA=(); [ "${MCC_KVM:-0}" = 1 ] && { KV=(--kvm); KA=(-enable-kvm -cpu host); }
: > "$W/serial.log"; rm -f "$W/vm.started"
"$R/tools/build/b" vm "${KV[@]}" --weight "$N" --max $((TMO + 300)) -- bash -c 'echo "$B_VM_STARTED" > "$0"; exec "${@:1}"' "$W/vm.started" "$Q" -machine q35 -m 1024 -smp "$N" "${KA[@]}" \
    -vga none -net none -display none -serial "file:$W/serial.log" -no-reboot \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF_CODE" \
    -drive if=none,id=esp,format=raw,file=fat:rw:$W/esp -device ide-hd,drive=esp,bus=ide.5 \
    2>"$W/qemu.stderr" & QP=$!
until [ -s "$W/vm.started" ] || ! kill -0 $QP 2>/dev/null; do sleep 2; done
t0=$SECONDS
until grep -aEq "\[MSGCAP-T\].*leak=|$stress_panic" "$W/serial.log" || ! kill -0 $QP 2>/dev/null || (( SECONDS - t0 > TMO )); do sleep 2; done
kill $QP 2>/dev/null; wait $QP 2>/dev/null
fail() { echo "MCC FAIL $* (log $W/serial.log)"; grep -aE "$stress_panic|MSGCAP" "$W/serial.log" | head -8; exit 1; }
grep -aEq "$stress_panic" "$W/serial.log" && fail "panic"
l=$(grep -ao '\[MSGCAP-T\].*leak=.*' "$W/serial.log" | head -1 | tr -d '\r')
[ -n "$l" ] || fail "no result within ${TMO}s"
want='[MSGCAP-T] rt=1 stale=1 reuse=1 range=1 ringh=1 xproc=500 bad=0 leak=0'
[ "$l" = "$want" ] || fail "got: $l"
echo "MCC PASS $l"
