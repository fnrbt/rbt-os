#!/usr/bin/env bash
# Linux oracle, then Linux nested under FSC through the same isolated peer.
# Run with tools/build/b run harness/hv/hv_egress.sh [--oracle-only].
set -euo pipefail
umask 077
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
cd "$ROOT"
source scripts/hostfiles.sh

if [[ ${1:-} != --vm ]]; then
    [[ $# == 0 || ( $# == 1 && $1 == --oracle-only ) ]]
    export WORKDIR=${WORKDIR:-$ROOT/models/gpu/runs/hv-egress-$$}
    export B_VM_MEM=2304
    # A separate process gets a separate systemd scope from the enclosing b run.
    tools/build/b vm --kvm --tag hv-egress -- bash harness/hv/hv_egress.sh --vm "$@"
    exit
fi
shift
oracle_only=${1:-}
EFI=${EFI:-${B_PIN_EFI:-}}
KERNEL=${KERNEL:-${VMLINUZ:-$ROOT/models/gpu/runs/.kernel/vmlinuz-$KVER}}
QEMU=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
if [[ ! -x $QEMU && -z ${QEMU_BIN:-}${B_PIN_DIR:-} ]]; then QEMU=qemu-system-x86_64; fi
[[ -s $KERNEL && -r $KERNEL ]]
mkdir -p "$WORKDIR"
SOCKDIR=$(sock_dir "$WORKDIR")
SOCK=$SOCKDIR/egress.sock
VM=
PEER=
stop() {
    local pid
    for pid in $VM $PEER; do kill "$pid" 2>/dev/null || true; done
    for pid in $VM $PEER; do wait "$pid" 2>/dev/null || true; done
    VM= PEER=
    rm -f "$SOCK"
}
trap stop EXIT
trap 'exit 130' INT
trap 'exit 143' TERM HUP

TMPDIR=$WORKDIR cc -static -O2 -Wall -Wextra -Werror harness/hv/egress_peer.c -o "$WORKDIR/peer"
export HV_TEST_SCRIPT=$ROOT/harness/hv/hvtest_egress.sh
HV_EGRESS_PEER=$WORKDIR/peer bash harness/hv/mkinitrd.sh "$WORKDIR/peer.cpio.gz"
bash harness/hv/mkinitrd.sh "$WORKDIR/client.cpio.gz"

# Neither VM has a SLIRP, tap, or host IP socket. The only uplink is this
# per-run Unix stream carrying Ethernet frames between two QEMU instances.
common=(-enable-kvm -cpu host -smp 1 -display none -vga none -nic none -monitor none -no-reboot)
linux=(-machine microvm -m 256 -kernel "$KERNEL")
virtio=(-device virtio-net-device,netdev=wire)
start_peer() {
    local dir=$1
    timeout "${TIMEOUT:-120}" "$QEMU" "${common[@]}" "${linux[@]}" "${virtio[@]}" \
        -initrd "$WORKDIR/peer.cpio.gz" -append 'console=ttyS0 quiet hvegress=peer' \
        -netdev "stream,id=wire,server=on,addr.type=unix,addr.path=$SOCK" \
        -serial "file:$dir/peer.log" >"$dir/peer.qemu" 2>&1 &
    PEER=$!
    grep -aE -m 1 'HVEGRESS-PEER-READY|HVEGRESS-.*FAIL' \
        < <(tail --pid="$PEER" -n +1 -Fs .1 "$dir/peer.log" 2>/dev/null) | grep -Fq HVEGRESS-PEER-READY
}

check_trial() {
    local dir=$1 client_ip=$2 client_router=$3 terminal=$4
    local rc=0
    if grep -aE -m 1 "$terminal|HVEGRESS-FAIL|HV-INIT-FAIL|KERNEL PANIC" \
        < <(tail --pid="$VM" -n +1 -Fs .1 "$dir/client.log" 2>/dev/null) | grep -aE "$terminal"; then
        grep -aE -m 1 'HVEGRESS-PEER-OK|HVEGRESS-.*FAIL' \
            < <(tail --pid="$PEER" -n +1 -Fs .1 "$dir/peer.log" 2>/dev/null) || rc=1
    else
        rc=1
    fi
    stop
    local marker
    for marker in 'HVLINUX-INIT-OK' "HVEGRESS-DHCP-OK ip=$client_ip router=$client_router dns=10.0.201.53" \
                  'HVEGRESS-DNS-OK 10.0.201.2' 'HVEGRESS-TCP-OK bytes=65536/65536'; do
        grep -aFq "$marker" "$dir/client.log" || { echo "MISSING: $marker"; rc=1; }
    done
    if [[ $client_ip == 10.0.100.2 ]]; then
        for marker in 'HVEGRESS-SCOPE-OK' 'dhcp lease 10.0.200.2/24 router 10.0.200.1' '[ND] unregister nd'; do
            grep -aFq "$marker" "$dir/client.log" || { echo "MISSING: $marker"; rc=1; }
        done
    fi
    grep -aFq 'HVEGRESS-PEER-OK src=10.0.200.2 bytes=65536/65536' "$dir/peer.log" || rc=1
    if grep -aE 'HVEGRESS-.*FAIL|HV-INIT-FAIL|KERNEL PANIC|\[HV\] stop:' "$dir/"*.log; then rc=1; fi
    grep -aE 'HVEGRESS-|\[HV\] teardown:' "$dir/"*.log || true
    if [[ $rc != 0 ]]; then tail -n 20 -- "$dir/"*.qemu "$dir/"*.log; fi
    echo "RESULT: $([[ $rc == 0 ]] && echo PASS || echo FAIL) $dir"
    return "$rc"
}

oracle=$WORKDIR/oracle
mkdir -p "$oracle"
: > "$oracle/client.log"
: > "$oracle/peer.log"
start_peer "$oracle" || { tail -n 20 -- "$oracle/peer.qemu" "$oracle/peer.log"; exit 1; }
timeout "${TIMEOUT:-120}" "$QEMU" "${common[@]}" "${linux[@]}" "${virtio[@]}" \
    -initrd "$WORKDIR/client.cpio.gz" -append 'console=ttyS0 quiet hvegress=oracle' \
    -netdev "stream,id=wire,server=off,addr.type=unix,addr.path=$SOCK" \
    -serial "file:$oracle/client.log" >"$oracle/client.qemu" 2>&1 &
VM=$!
check_trial "$oracle" 10.0.200.2 10.0.200.1 'HVEGRESS-TCP-OK'
[[ $oracle_only != --oracle-only ]] || exit 0

nested=$WORKDIR/nested
[[ -s $EFI ]]
mkdir -p "$nested/esp/EFI/BOOT"
cp "$EFI" "$nested/esp/EFI/BOOT/BOOTX64.EFI"
printf 'exit\n' >"$nested/input"
# Version 1, launch 0, TCP 1977 at 10.0.201.2, DNS 10.0.201.53 (network byte order).
printf '\001\000\007\271\012\000\311\002\012\000\311\065' >"$nested/egress"
: > "$nested/client.log"
: > "$nested/peer.log"
start_peer "$nested" || { tail -n 20 -- "$nested/peer.qemu" "$nested/peer.log"; exit 1; }
timeout "${TIMEOUT:-120}" "$QEMU" "${common[@]}" -machine q35 -m 2048 \
    -drive "if=pflash,format=raw,readonly=on,file=${OVMF:-$OVMF_CODE}" \
    -drive "format=raw,file=fat:rw:$nested/esp" \
    -netdev "stream,id=wire,server=off,addr.type=unix,addr.path=$SOCK" \
    -device virtio-net-pci,netdev=wire,disable-modern=on,disable-legacy=off,romfile= \
    -serial "file:$nested/client.log" \
    -fw_cfg name=opt/fsc/hv,string=linux -fw_cfg "name=opt/fsc/hv/egress,file=$nested/egress" \
    -fw_cfg name=opt/fsc/hv/input/sync,string=1 \
    -fw_cfg 'name=opt/fsc/hv/cmdline,string=hvserial=ack log_buf_len=1M' \
    -fw_cfg "name=opt/fsc/hv/kernel,file=$KERNEL" \
    -fw_cfg "name=opt/fsc/hv/initrd,file=$WORKDIR/client.cpio.gz" \
    -fw_cfg "name=opt/fsc/hv/input,file=$nested/input" >"$nested/client.qemu" 2>&1 &
VM=$!
check_trial "$nested" 10.0.100.2 10.0.100.1 '\[HV\] teardown: free pages .* OK'
