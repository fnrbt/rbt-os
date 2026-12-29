#!/usr/bin/env bash
# Linux and RBT on the same LPSS I2C touchpad of one PCH family, under KVM, on vst.
#
#   QEMU_BIN=... MODEL_SO=... OS_EFI=... HID_FAMILY=spt|cnp [HID_NACK_INPUT=0] bash models/hid/run_lpss.sh
#
# QEMU_BIN    QEMU with fsc-pci-model
# MODEL_SO    published libfakehid_model.so
# OS_EFI      RBT EFI image
# HID_FAMILY  spt (INT344B) or cnp (INT34BB); multi/touchpad/host.sh reads it
# HID_NACK_INPUT  1 (default): the model NACKs the first input-report read once
#             and the linux and rbt verdicts require exactly that fault; 0: normal run
# VST_LOCK_WAIT  seconds each boot waits for the lock (default 600)
# WORKDIR     parent of the run directory (default models/hid/runs)
#
# Three boots always run, one at a time, each under /tmp/vst-qemu.lock:
#   linux, rbt   the touchpad works
#   rbt_reset    RBT only, no gesture or NACK: RESET completes after 1700 ms, past
#                the driver's 1000 ms wait; the driver must give up and mask the pad
# Every boot also has a bare LPSS I2C controller at 00:14.0 (HID_SECOND_LPSS=1), below
# the touchpad's 00:15.0: the OS must pick the controller ACPI names, not the first one.
# Each leg passes only if the bare controller's log shows no transactions, aborts or lint.
# Everything stays in the run directory. Exit: 0 all PASS, 1 any FAIL, 2 setup.
set -uo pipefail
H=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
ROOT=$(cd "$H/../.." && pwd)
die() { echo "run_lpss: $*" >&2; exit 2; }

[[ $(hostname -s) = vst ]] || die "runs on vst only"
case "${HID_FAMILY:-}" in
    spt|cnp) ;;
    *) die "set HID_FAMILY=spt or cnp" ;;
esac
for v in QEMU_BIN MODEL_SO OS_EFI; do
    [[ -n ${!v:-} ]] || die "set $v"
    p=$(realpath -e -- "${!v}") && [[ -f $p && -r $p && -s $p ]] || die "$v is not a readable file: ${!v}"
    printf -v "$v" '%s' "$p"
done
[[ -x $QEMU_BIN ]] || die "QEMU_BIN is not executable: $QEMU_BIN"
[[ -r /dev/kvm && -w /dev/kvm ]] || die "no access to /dev/kvm"
HID_NACK_INPUT=${HID_NACK_INPUT:-1}
[[ $HID_NACK_INPUT = [01] ]] || die "set HID_NACK_INPUT=0 or 1"
HID_SECOND_LPSS=1
export QEMU_BIN MODEL_SO OS_EFI HID_FAMILY HID_NACK_INPUT HID_SECOND_LPSS

base=${WORKDIR:-$H/runs}
mkdir -p -- "$base" && RUN=$(mktemp -d -p "$base" "lpss-$HID_FAMILY.XXXXXXXX") && RUN=$(realpath -- "$RUN") || die "no run directory"
mkdir -- "$RUN/linux" "$RUN/rbt" "$RUN/rbt/hook" "$RUN/rbt_reset" "$RUN/rbt_reset/hook" || die "no run directory"
echo "run_lpss: $RUN"

VST_LOCK_WAIT=${VST_LOCK_WAIT:-600}
LOCK=(flock -w "$VST_LOCK_WAIT" -E 3 /tmp/vst-qemu.lock)

run_linux() {
    local rc
    "${LOCK[@]}" env VST_LOCK_HELD=1 DRY_RUN=0 ACCEL=kvm ICOUNT=off MACHINE=q35 \
        DEVICE=touchpad IRQ_MODE=gpio TESTS="reload suspend base teardown" \
        NAME="lpss-$HID_FAMILY" WORKDIR="$RUN/linux" bash "$H/run_oracle.sh"
    rc=$?
    (( rc == 0 )) || { echo "FAIL: run_oracle.sh exit status $rc"; return 1; }
}

# The driver timed out and closed; the completion then latched on the masked pad.
reset_check() {
    local log=$DEV_DIR/model.log bad=0 s pass
    for s in '[TPD] reset: cmd=0 irq=0 ' '[TPD] No RESET completion IRQ; touchpad disabled' \
             '[TPD] touchpad driver not started'; do
        grep -aFq -- "$s" "$SERIAL_LOG" || { echo "FAIL: serial log lacks: $s"; bad=1; }
    done
    for s in 'touchpad registered' '[INPUT]'; do
        ! grep -aF -- "$s" "$SERIAL_LOG" || { echo "FAIL: serial log has: $s"; bad=1; }
    done
    [[ -r $log ]] || { echo "FAIL: no model log"; return 1; }
    ! grep -aF HWLINT "$log" || { echo "FAIL: model HWLINT"; bad=1; }
    ! grep -aF '[fakehid] FAIL ' "$log" || { echo "FAIL: model verdict"; bad=1; }
    pass=$(grep -aF '[fakehid] PASS ' "$log")
    [[ -n $pass && $pass != *$'\n'* ]] || { echo "FAIL: want exactly one model PASS line"; bad=1; }
    echo "${pass:-no model PASS line}"
    for s in 'resets=1' 'aborts=0' 'errors=0' 'gpio: events=1 locked_writes=0 irq=False'; do
        [[ " $pass " = *" $s "* ]] || { echo "FAIL: model summary lacks: $s"; bad=1; }
    done
    return "$bad"
}

run_rbt_reset() { run_rbt rbt_reset; }

run_rbt() (
    leg=${1:-rbt}
    source "$ROOT/scripts/hostfiles.sh"   # OVMF_CODE; in this subshell, as it also sets KVER
    W=$RUN/$leg bad=0
    export TMPDIR=$W MODE=os MACHINE=q35 DEV=touchpad DEV_ARG=gpio DEV_ADDR=15.0 DEV_PCI=0000:00:15.0
    export DEV_HOOK_DIR=$H/multi/touchpad DEV_DIR=$W/hook FAKEHID_SO=$MODEL_SO
    export SERIAL_LOG=$W/serial.log QEMU_STDERR=$W/qemu-stderr.log
    set +u
    source "$DEV_HOOK_DIR/host.sh" || exit 1
    dev_check_available || exit 1
    dev_prepare >"$DEV_DIR/prepare.log" 2>&1 || { cat "$DEV_DIR/prepare.log"; echo "FAIL: dev_prepare"; exit 1; }
    variant=()
    [[ $leg = rbt_reset ]] && variant=(late-reset)
    dev_qemu_args "${variant[@]}" >"$DEV_DIR/qemu-args.txt" || { echo "FAIL: dev_qemu_args"; exit 1; }
    mapfile -t devargs <"$DEV_DIR/qemu-args.txt"
    install -Dm0644 -- "$OS_EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI" || exit 1
    sha256sum "$OS_EFI" "$MODEL_SO" "$QEMU_BIN" >"$W/inputs.sha256"

    cmd=("$QEMU_BIN" -machine q35 -accel kvm -cpu host -m 2048 -smp 1
         -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE"
         -drive "if=none,id=esp,format=raw,file=fat:rw:$W/esp" -device ide-hd,drive=esp,bus=ide.5
         "${devargs[@]}" -vga none -net none -display none -serial stdio -monitor none -no-reboot)
    printf '%q ' "${cmd[@]}" >"$W/cmdline.txt"; echo >>"$W/cmdline.txt"
    # RBT does not power off: SIGTERM ends QEMU, and the model then logs its verdict.
    "${LOCK[@]}" timeout -k 10 18s "${cmd[@]}" </dev/null >"$W/serial.raw" 2>"$QEMU_STDERR"
    rc=$?
    echo "$rc" >"$W/qemu-exit.txt"
    tr -d '\r' <"$W/serial.raw" >"$SERIAL_LOG"
    case $rc in
        124) ;;
        3) echo "FAIL: QEMU did not run (lock busy for $VST_LOCK_WAIT s) or exited with status 3"; bad=1 ;;
        137) echo "FAIL: QEMU ignored SIGTERM and was killed"; bad=1 ;;
        *) echo "FAIL: QEMU ended before the 18 s limit, status $rc"; bad=1 ;;
    esac

    if [[ $leg = rbt_reset ]]; then reset_check; else dev_os_check; fi ||
        { echo "FAIL: touchpad check"; bad=1; }
    # No panic, PCI scan and dispatch reached, no QEMU errors.
    python3 -I "$ROOT/harness/multi/kcheck.py" os "$W" || { echo "FAIL: kernel check"; bad=1; }
    exit "$bad"
)

# No I2C transaction, not even an aborted one, reached the bare controller.
bare_check() {
    local log=$RUN/$1/hook/bare.log bad=0 last
    [[ -r $log ]] || { echo "FAIL: no bare controller log"; return 1; }
    ! grep -aF HWLINT "$log" || { echo "FAIL: bare controller HWLINT"; bad=1; }
    last=$(grep -aE '\[fakehid\] (PASS|FAIL) ' "$log" | tail -n 1)
    echo "bare: ${last:-no verdict line}"
    [[ $last = *'[fakehid] PASS dw: transactions=0 bytes=0 aborts=0 lint=0' ]] ||
        { echo "FAIL: bare controller was used or has no clean verdict"; bad=1; }
    return "$bad"
}

fail=0
for os in linux rbt rbt_reset; do
    echo "== $os"
    { "run_$os"; rc=$?; bare_check "$os" && (( rc == 0 )); } 2>&1 | tee "$RUN/$os.log"
    if (( PIPESTATUS[0] == 0 )); then r=PASS; else r=FAIL; fail=1; fi
    echo "$os $HID_FAMILY $r" >>"$RUN/summary.txt"
done
echo "== summary ($RUN)"
cat "$RUN/summary.txt"
exit "$fail"
