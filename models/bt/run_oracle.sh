#!/usr/bin/env bash
# Linux oracle for the fakebt dongles (models/bt): an unmodified Ubuntu kernel
# with its stock btusb/btintel/btmtk stack and the distribution's BlueZ tools,
# against Native/out/libfakebt_model.so on QEMU's fsc-usb-model behind
# qemu-xhci.  Runs on vst only; do NOT start QEMU on other hosts.
#
# harness/run_bt.sh builds the initrd and runs the VM.  This wrapper supplies
# the host files, oracle_guest.sh (driver unload/reload and USB unplug/replug by
# de-authorisation, USB autosuspend; before the functional tests) and
# oracle_verdict.py on top of harness/bt_verdict.py.
#
# Env:
#   PROFILE     ax211 (default) | mt7922
#   TESTS       bt_guest.sh tests (default "setup power cycle scan lescan pair
#               l2ping rfkill ctl"); hid, audio and suspend-reset each
#               need their own run (they change the radio peer or the kernel
#               command line).  "suspend" (without a controller reset) cannot
#               pass here: QEMU's xHCI has no state restore (USBSTS.SRE on
#               resume), so Linux always resets the bus.  suspend-reset covers
#               system suspend, oracle_guest.sh covers USB selective suspend.
#   MODEL_SO    model library (default Native/out/libfakebt_model.so)
#   BLUEZ_ROOT  unpacked bluez + rfkill .debs (default runs/.bluez/root); not
#               needed when the tools are installed.  To create it:
#               mkdir -p runs/.bluez/deb runs/.bluez/root && cd runs/.bluez/deb &&
#               apt-get download bluez rfkill &&
#               for d in *.deb; do dpkg-deb -x "$d" ../root; done
#   KVER        guest kernel (default 7.0.0-38-generic)
#   TIMEOUT     QEMU limit in s (default 600); NAME, WORKDIR, ICOUNT, SMP,
#               MODEL_ARGS as in run_bt.sh
#   VST_LOCK    lock file (default /tmp/vst-qemu.lock)
# Exit status = verdict (0 = PASS), 3 = setup error.
set -uo pipefail
H="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export ROOT="$(cd "$H/../.." && pwd)"
export KVER="${KVER:-7.0.0-38-generic}"
source "$ROOT/scripts/hostfiles.sh"
export PROFILE="${PROFILE:-ax211}"
export TESTS="${TESTS:-setup power cycle scan lescan pair l2ping rfkill ctl}"
export NAME="${NAME:-oracle-$PROFILE}"
export WORKDIR="${WORKDIR:-$H/runs/$NAME}"
export TIMEOUT="${TIMEOUT:-600}"
export MODROOT="${MODROOT:-/}" VMLINUZ="${VMLINUZ:-/boot/vmlinuz-$KVER}" BUSYBOX="${BUSYBOX:-/usr/bin/busybox}"
export QEMU_LOCK="${VST_LOCK:-/tmp/vst-qemu.lock}" GUEST_PRE="$H/oracle_guest.sh"
if [[ -z "${QEMU_BIN:-}" ]]; then
    QEMU_BIN="$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64"
    [[ -x "$QEMU_BIN" ]] || QEMU_BIN="$ROOT/fakegpu/qemu/prefix/bin/qemu-system-x86_64"
fi
export QEMU_BIN
BLUEZ_ROOT="${BLUEZ_ROOT:-$H/runs/.bluez/root}"
[[ -d "$BLUEZ_ROOT" ]] && PATH="$BLUEZ_ROOT/usr/bin:$BLUEZ_ROOT/usr/sbin:$BLUEZ_ROOT/usr/libexec/bluetooth:$PATH"

bash "$H/harness/run_bt.sh"
base_rc=$?
[[ $base_rc = 3 || $base_rc = 2 ]] && exit "$base_rc"
python3 -I "$H/oracle_verdict.py" "$WORKDIR" --profile "$PROFILE" --kver "$KVER" --base-rc "$base_rc" \
    --json "$WORKDIR/oracle-verdict.json" | tee "$WORKDIR/oracle-verdict.txt"
rc=${PIPESTATUS[0]}
echo "ORACLE RESULT: $([[ $rc -eq 0 ]] && echo PASS || echo FAIL) ($NAME)"
exit "$rc"
