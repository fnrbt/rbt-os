#!/usr/bin/env bash
# B_PINS='efi qemu' tools/build/b run bash scripts/test_vnet_restart.sh
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
source "$root/scripts/hostfiles.sh"
efi=${OS_EFI:-${B_PIN_EFI:?run under tools/build/b with the EFI pin}}
qemu=${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
work=${WORKDIR:?set WORKDIR to a unique absolute directory}
mkdir -p "$work/esp/EFI/BOOT"
install -m 0644 "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
serial=$work/serial.log
: > "$serial"
duration=${GUARD_TIMEOUT:-35}
transport=${VNET_TRANSPORT:-legacy}
case "$transport" in
    legacy) device=virtio-net-pci,disable-modern=on ;;
    modern) device=virtio-net-pci,disable-legacy=on ;;
    *) echo "VNET_TRANSPORT must be legacy or modern" >&2; exit 2 ;;
esac
irq=${VNET_IRQ:-msix}
case "$irq" in
    msix) ;;
    poll) device+=,vectors=0 ;;
    *) echo "VNET_IRQ must be msix or poll" >&2; exit 2 ;;
esac
accel=()
if [[ ${B_KVM:-0} = 1 ]]; then accel=(-accel kvm -cpu host); fi
"$root/tools/build/b" vm hold --pid "$BASHPID" --mem 1024 --max "$((duration + 5))" --tag vnet-restart
# The peer binds an ephemeral port itself, so parallel guests cannot race
# between selecting a free port and starting the listener.
peerlog=$work/bulk_peer.log
: > "$peerlog"
python3 -I "$root/models/nic/harness/bulk_peer.py" 0 "$peerlog" &
peer=$!
cleanup() {
    if [[ -n ${vm:-} ]]; then kill "$vm" 2>/dev/null || :; wait "$vm" 2>/dev/null || :; fi
    kill "$peer" 2>/dev/null || :
    wait "$peer" 2>/dev/null || :
}
trap cleanup EXIT
read -r status addr < <(timeout 4 tail --pid="$peer" -n +1 -fs .05 "$peerlog")
[[ $status = listening && $addr =~ ^127\.0\.0\.1:[0-9]+$ ]] || { echo "FAIL: bulk peer startup" >&2; exit 1; }
# Bound QEMU itself, not the build/VM admission queue.
timeout "$duration" "$qemu" -machine q35 "${accel[@]}" -m 1024 -smp 2 -display none -vga none -monitor none -no-reboot \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$work/esp" -serial "file:$serial" \
    -netdev user,id=net -device "$device,netdev=net" \
    -fw_cfg "name=opt/fsc/nd_port_virtio,string=${addr##*:}" \
    -fw_cfg name=opt/fsc/vnet-restart,string=1 > "$work/qemu.log" 2>&1 &
vm=$!
grep -aEm1 '\[GUARD\]|\[VNET\].*(FAIL|failed)|KERNEL PANIC|\[PANIC\]|\[ND\] FAIL' \
    < <(tail --pid="$vm" -n +1 -Fs .1 "$serial") || true
if ! awk -v mode="$transport" -v irq="$irq" '
    /\[VNET\] virtio-net / {
        ++worker
        if (!index($0, " irq " irq " ") || !index($0, " " mode)) bad = 1
        for (i = 1; i <= NF; i++) {
            if ($i ~ /^rxq=/) rxq[worker] = substr($i, 5) + 0
            if ($i ~ /^txq=/) txq[worker] = substr($i, 5) + 0
        }
    }
    /\[ND[0-9]+:virtio\] tcp bulk sent=262144 recv=262144 errors=0 / { ++bulk[worker] }
    /\[ND[0-9]+:virtio\] driver rx=/ {
        for (i = 1; i <= NF; i++) {
            if ($i ~ /^rx=/) rx[worker] = substr($i, 4) + 0
            if ($i ~ /^tx=/) tx[worker] = substr($i, 4) + 0
            if ($i ~ /^irqs=/ && (substr($i, 6) + 0 > 0) != (irq == "msix")) bad = 1
        }
    }
    /\[VNET\] retired rx=/ {
        retired = worker == 1 && index($0, "retired rx=" rxq[1] " rings=4 queues=2")
    }
    /\[VNET\] restart OK: old worker buffer reaped, fresh serial/ { restarted = retired && worker == 2 }
    /\[GUARD\] PASS: ownership, reap, and live client after driver restart/ { done = restarted }
    END {
        for (i = 1; i <= 2; i++)
            if (bulk[i] != 2 || !rxq[i] || !txq[i] || rx[i] <= rxq[i] || tx[i] <= txq[i]) bad = 1
        exit (bad || !done || worker != 2)
    }
' "$serial" ||
   grep -aqE 'KERNEL PANIC|\[PANIC\]|\[GUARD\] FAIL|\[BUFCAP\] STRICT|\[RINGCAP\] bad|\[VNET\].*(FAIL|failed|lost interrupt)' "$serial"; then
    grep -aE '\[VNET\]|\[ND|\[BUFCAP\]|\[GUARD\]|PANIC' "$serial" | tail -50 >&2 || true
    echo "FAIL: virtio-net process restart ($serial)" >&2
    exit 1
fi
python3 -I - "$peerlog" <<'PY'
import hashlib, sys
n = 256 * 1024
data = bytes((((i * 0x7E3779B1) >> 16) ^ (i >> 8)) & 255 for i in range(n))
rx = hashlib.sha256(data).hexdigest()
tx = hashlib.sha256(bytes(b ^ 0x5A for b in data)).hexdigest()
with open(sys.argv[1]) as log:
    connections = log.readlines()[1:]
if len(connections) != 4 or any(
    not line.startswith(f"conn {i} len {n} recv_sha {rx} sent_sha {tx} ")
    for i, line in enumerate(connections, 1)
):
    sys.exit(f"FAIL: missing or incorrect TCP transfer ({sys.argv[1]})")
PY
echo "PASS: virtio-net $transport $irq restart, complete RX reap and four verified TCP transfers ($serial)"
