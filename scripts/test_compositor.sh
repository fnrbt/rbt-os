#!/usr/bin/env bash
# Compositor acceptance on the native RBT EFI. COMPOSITOR_MODE selects:
#   native: stock QEMU with virtio-gpu (transfer + flush), headless. Check
#     client pixels before and after sending real PS/2 input over QMP, and
#     require the echo and response on the repainted console surface.
#   intel: the laptop-seed golden, Intel flips, HWLINT and Linux reverse check.
#   both (default): run both against the same EFI.
# Both check surface ownership, buffer accounting, client reaping and console
# logging under load. Intel also gates scheduler latency under its virtual
# clock. OS_EFI overrides the pinned image;
# QEMU overrides the stock binary for the native run only.
set -uo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="${ROOT:-$(cd "$HERE/.." && pwd)}"
mode="${COMPOSITOR_MODE:-both}"
case "$mode" in both|native|intel) ;; *) echo "COMPOSITOR: unknown mode '$mode'" >&2; exit 2 ;; esac
export WORKDIR="${WORKDIR:-$ROOT/models/gpu/runs/compositor-$(date +%m%d-%H%M%S)-$$}"
export SEED_STATE="${SEED_STATE:-$ROOT/models/gpu/harness/reference/seed_laptop_edp_1920x1080.json}"
export GOLDEN="${GOLDEN:-$ROOT/models/gpu/harness/reference/os_compositor_laptop_edp_1920x1080.png}"
export FW_CFG="name=opt/fsc/compdemo,string=1"
export DONE_RE='compositor client done|KERNEL PANIC|\*\*\* system halted'
export DONE_GRACE="${DONE_GRACE:-3}"
export TIMEOUT="${TIMEOUT:-200}"
LAT_MAX_US="${LAT_MAX_US:-20000}"
mkdir -p "$WORKDIR" || exit 2
WORKDIR="$(cd "$WORKDIR" && pwd)"
efi="$WORKDIR/fsc-fakegpu-vfio-BOOTX64.EFI"
if [[ -n "${OS_EFI:-}" ]]; then
    if [[ ! -s "$OS_EFI" ]]; then
        echo "COMPOSITOR: no EFI at $OS_EFI" >&2
        exit 2
    fi
    [[ "$OS_EFI" -ef "$efi" ]] || cp -- "$OS_EFI" "$efi" || exit 2
    echo "compositor: using $OS_EFI"
    sha256sum -- "$efi" || exit 2
    export SKIP_BUILD=1
fi
bash "$HERE/run_fake_gpu_vfio_user.sh" --build-only || exit 1
export SKIP_BUILD=1

check_demo_log() {
    local backend=$1 log=$2 fails=0 want ham lat
    if [[ ! -s "$log" ]]; then
        echo "FAIL: missing compositor serial log: $log"
        return 1
    fi
    if grep -aEm1 'KERNEL PANIC|\*\*\* system halted' "$log"; then
        fails=$((fails + 1))
    fi
    for want in \
        '\[GPU-P\] console is surface 0 ' \
        'compositor client: A open -> 1' \
        'compositor client: absent port cannot create -> -1' \
        'compositor client: frame-only port cannot create an input window -> -1' \
        'compositor client: A create 320x200 at 120,140 -> 1' \
        'compositor client: A cannot move reused slot with stale token -> 0' \
        'compositor client: A present blue -> 1' \
        'compositor client: A replay without a new buffer grant -> 0' \
        'compositor client: A present green (replaces blue) -> 1' \
        'compositor client: B open -> 1' \
        'compositor client: B create 260x160 at 300,220 -> 2' \
        'compositor client: B present orange (over A) -> 1' \
        "compositor client: B destroy A's surface (not its own) -> 0" \
        'compositor client: B present to a stale sid -> 0' \
        'compositor client: B exits with a queued present -> 1' \
        '\[GPU-P\] client 1 gone: surfaces destroyed, bufs released' \
        'compositor client: B reaped by the GPU proc -> 1' \
        'compositor client: A move to 160,180 -> 1' \
        'compositor client done: composes=[0-9]* bufs released by the GPU proc=4 clients connected=2 reaped=1' \
        'console: rendered by the GPU proc bytes=[0-9]* queued=[0-9]* drops=[0-9]*' \
        'putc hammer: procs done=3 of 3' \
        '\[BUF\] live=[0-9]* .* copied=0 bad=0 oob=0'; do
        grep -aq -- "$want" "$log" || { echo "FAIL: compositor log: missing /$want/"; fails=$((fails + 1)); }
    done
    # Ignore any raw putc prefix; require all 600 distinct intact lines.
    ham=$(tr -d '\r' < "$log" | grep -aoE '\[HAM\] proc [0-2] line [0-9]+$' | sort -u | wc -l)
    if [[ "$ham" != 600 ]]; then
        echo "FAIL: putc hammer: $ham of 600 lines in the log"
        fails=$((fails + 1))
    else
        echo "putc hammer: 600 of 600 lines; $(grep -ao 'drops=[0-9]*' "$log" | tail -n 1) on the console"
    fi
    lat=$(grep -ao 'latency probe: worst wait=[0-9]*us' "$log" | tail -n 1 | sed 's/.*=//; s/us//')
    if [[ -z "$lat" ]]; then
        echo "FAIL: no latency probe line"
        fails=$((fails + 1))
    elif [[ "$backend" == intel ]]; then
        if (( lat > LAT_MAX_US )); then
            echo "FAIL: latency: worst wait ${lat}us > ${LAT_MAX_US}us"
            fails=$((fails + 1))
        else
            echo "latency: worst wait ${lat}us (limit ${LAT_MAX_US}us)"
        fi
    else
        # Stock QEMU measures the wait including host vCPU descheduling.
        echo "native latency (includes host scheduling): worst wait ${lat}us"
    fi
    (( fails == 0 ))
}

run_native() (
    source "$HERE/hostfiles.sh" || exit 1
    source "$HERE/timescale.sh"
    ts_scale TIMEOUT
    local d sock qpid status=0 machine=q35 cpu=max
    # Match the desktop probes' CPU features, including on the headless path.
    if [[ -r /dev/kvm && -w /dev/kvm ]]; then machine+=,accel=kvm; cpu=host; fi
    d=$(mktemp -d "$WORKDIR/native.XXXXXX") || exit 1
    sock="$(sock_dir "$d")/qmp.sock"
    cd "$d" || exit 1
    install -Dm644 "$efi" esp/EFI/BOOT/BOOTX64.EFI || exit 1
    echo "compositor: native $machine virtio-gpu, artifacts $d"
    "$ROOT/tools/build/b" vm --max "$TIMEOUT" --tag compositor-native -- \
        "${QEMU:-/usr/bin/qemu-system-x86_64}" -machine "$machine" -cpu "$cpu" -smp 1 -m 512 \
        -drive "if=pflash,format=raw,readonly=on,file=${OVMF:-$OVMF_CODE}" \
        -drive format=raw,file=fat:rw:esp -vga none -device virtio-gpu-pci \
        -display none -net none -serial file:serial.log -no-reboot \
        -fw_cfg "$FW_CFG" -qmp "unix:$sock,server=on,wait=off" >qemu.out 2>&1 &
    qpid=$!
    trap 'kill "$qpid" 2>/dev/null; wait "$qpid" 2>/dev/null; rm -f "$sock"' EXIT
    export QMP_PID="$qpid" COMP_SCREEN_CHECK="$HERE/verify_compositor_screen.py"
    export SHOTCHECK='python3 -I "$COMP_SCREEN_CHECK" ./serial.log {} >{}.check 2>&1'
    if python3 -I "$HERE/qmp_drive.py" "$sock" serial.log . \
        'wait:(?s)\A(?=.*\[GPU-V\] Bound)(?=.*\[CON\] console pid)(?=.*latency probe: worst wait=):'"$TIMEOUT" \
        shotcheck:before:10; then
        if python3 -I "$HERE/qmp_drive.py" "$sock" serial.log . \
            'keys:help\n' shotcheck:after:15 quit; then
            wait "$qpid" || status=1
        else
            status=1
        fi
    else
        status=1
    fi
    for check in ./*.ppm.check; do
        [[ ! -f "$check" ]] || { echo "$check:"; cat "$check"; }
    done
    check_demo_log native serial.log || status=1
    if (( status != 0 )); then tail -10 qemu.out; fi
    exit "$status"
)

rc=0
if [[ "$mode" != intel ]]; then run_native || rc=1; fi
if [[ "$mode" != native ]]; then
    "$ROOT/models/gpu/harness/accept_os.sh" || rc=1
    check_demo_log intel "$WORKDIR/fsc-fakegpu-vfio-qemu.log" || rc=1
fi
if (( rc == 0 )); then echo "COMPOSITOR: PASS ($mode)"; exit 0; fi
echo "COMPOSITOR: FAIL ($mode; workdir $WORKDIR)"
exit 1
