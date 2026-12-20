#!/usr/bin/env bash
# Same NIC, subnet, MAC, and content-checked TCP transfer in both guests.
# Default: 82540EM (e1000). Select 82574L with E1000_MODEL=e1000e in both legs.
#   bash scripts/test_e1000.sh linux VMLINUZ DRIVER.KO[.zst] STATIC_BUSYBOX
#   OVMF_CODE=... OVMF_VARS=... bash scripts/test_e1000.sh os BOOTX64.EFI
# E1000_RECOVERY=1: pull the cable on first carrier and restore it only after
# the guest reports link down. Require the full traffic test after recovery.
# Set QEMU_BIN to select a KVM-enabled QEMU with user networking.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
mode=${1:-}
if ! [[ ($mode = linux && $# = 4) || ($mode = os && $# = 2) ]]; then
    echo "usage: [E1000_MODEL=e1000|e1000e] $0 linux VMLINUZ DRIVER.KO[.zst] STATIC_BUSYBOX | os BOOTX64.EFI" >&2
    exit 2
fi
model=${E1000_MODEL:-e1000}
recovery=${E1000_RECOVERY:-0}
if [[ $recovery != 0 && $recovery != 1 ]]; then
    echo "E1000_RECOVERY must be 0 or 1" >&2
    exit 2
fi
case $model in
    e1000)  chip=82540EM; id=100e ;;
    e1000e) chip=82574L;  id=10d3 ;;
    *) echo "unknown E1000_MODEL: $model" >&2; exit 2 ;;
esac
work=$(mktemp -d "${TMPDIR:-/tmp}/$model-$mode.XXXXXXXX")
cleanup() {
    local status=$?
    for pid in ${vm_pid:-} ${peer_pid:-}; do
        kill "$pid" 2>/dev/null || :
        wait "$pid" 2>/dev/null || :
    done
    if (( status )) || [[ ${KEEP:-0} = 1 ]]; then
        echo "$model logs: $work" >&2
    else
        rm -rf "$work"
    fi
}
trap cleanup EXIT
mac=52:54:00:${id:0:2}:${id:2:2}:07
args=(-machine q35,accel=kvm -cpu host -smp 2 -m 1024 -display none -monitor none -serial stdio -no-reboot
      -netdev user,id=lan,net=10.0.2.0/24 -device "$model,id=nic,netdev=lan,addr=07.0,romfile=,mac=$mac")
if (( recovery )); then
    args+=(-qmp "unix:$work/qmp,server=on,wait=off")
fi

set_link() {
    python3 -I - "$work/qmp" "$1" <<'PY'
import json, socket, sys
with socket.socket(socket.AF_UNIX) as sock:
    sock.settimeout(5)
    sock.connect(sys.argv[1])
    stream = sock.makefile('rb')
    if 'QMP' not in json.loads(stream.readline()):
        sys.exit('missing QMP greeting')

    def command(op, **args):
        sock.sendall(json.dumps({'execute': op, 'arguments': args}).encode() + b'\n')
        while True:
            reply = json.loads(stream.readline())
            if 'event' not in reply:
                if 'return' not in reply:
                    sys.exit(f'{op}: {reply}')
                return

    command('qmp_capabilities')
    command('set_link', name='nic', up=sys.argv[2] == 'up')
PY
}

# Let the peer reserve the ephemeral port. Its first log record is the ready signal.
mkfifo "$work/peer"
exec {peer_fd}<>"$work/peer"
python3 -I "$root/fakenic/harness/bulk_peer.py" 0 "$work/peer" &
peer_pid=$!
read -r -t 5 -u "$peer_fd" state address
[[ $state = listening ]]
port=${address##*:}
python3 -I - "$work" "$mode" <<'PY'
from hashlib import sha256
from pathlib import Path
import sys
w = Path(sys.argv[1])
n = 256 * 1024
payload = bytes((((i * 0x7E3779B1) >> 16) ^ (i >> 8)) & 255 for i in range(n))
a = sha256(payload).hexdigest()
b = sha256(bytes(x ^ 0x5A for x in payload)).hexdigest()
(w / 'expected').write_text(f'conn 1 len {n} recv_sha {a} sent_sha {b}\n')
if sys.argv[2] == 'linux':
    (w / 'initrd').mkdir()
    (w / 'initrd/request').write_bytes(f'{n:016x}'.encode() + payload)
    (w / 'initrd/check').write_text(f'{b}  /reply\n')
PY
if [[ $mode = linux ]]; then
    dir=$work/initrd
    mkdir "$dir"/{bin,proc,sys,dev}
    install -m755 "$4" "$dir/bin/busybox"
    ln -s busybox "$dir/bin/sh"
    case $3 in
        *.zst) zstd -dq -c "$3" > "$dir/$model.ko" ;;
        *) cp "$3" "$dir/$model.ko" ;;
    esac
    echo "$port" > "$dir/port"
    echo "$model 0x$id $mac $recovery" > "$dir/nic"
    cat > "$dir/lease" <<'SH'
#!/bin/sh
set -e
if [ "$1" = bound ]; then
    [ "$ip" = 10.0.2.15 ] && [ "$router" = 10.0.2.2 ] || exit 1
    ip addr add "$ip/24" dev "$interface"
    echo "[Linux eth0] dhcp lease $ip/24 router $router" > /lease.log
fi
SH
    cat > "$dir/init" <<'SH'
#!/bin/sh
set -e
export PATH=/bin
/bin/busybox --install -s /bin
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs devtmpfs /dev
read -r model id mac recovery < /nic
insmod "/$model.ko"
net=/sys/class/net/eth0
[ "$(basename "$(readlink "$net/device/driver")")" = "$model" ]
[ "$(cat "$net/device/vendor")" = 0x8086 ]
[ "$(cat "$net/device/device")" = "$id" ]
[ "$(cat "$net/address")" = "$mac" ]
wait_carrier() {
    n=0
    while read -r state < "$net/carrier" && [ "$state" != "$1" ]; do
        [ "$n" -lt 150 ] || { echo "carrier timeout waiting for $1"; exit 1; }
        usleep 100000
        n=$((n+1))
    done
    [ "$state" = "$1" ]
    if [ "$1" = 1 ]; then
        [ "$(cat "$net/speed")" = 1000 ]
        [ "$(cat "$net/duplex")" = full ]
        echo "[Linux eth0] link up mbps=1000 duplex=full"
    else
        echo "[Linux eth0] link down"
    fi
}
ip link set eth0 up
wait_carrier 1
if [ "$recovery" = 1 ]; then
    wait_carrier 0
    wait_carrier 1
fi
echo "$model 8086:${id#0x} mac $mac link 1000/full"
udhcpc -i eth0 -s /lease -T 2 -t 5 -n -q
cat /lease.log
ping -c 4 -i 0.2 -w 5 10.0.2.2 > /ping.log
cat /ping.log
grep -q '4 packets received' /ping.log
ip neigh show dev eth0 | grep '^10\.0\.2\.2 .*lladdr '
nc -w 5 10.0.2.2 "$(cat /port)" < /request > /reply
sha256sum -c /check
[ "$(cat "$net/statistics/rx_errors")" = 0 ]
[ "$(cat "$net/statistics/tx_errors")" = 0 ]
echo "Linux $model PASS"
poweroff -f
SH
    chmod +x "$dir"/{init,lease}
    (cd "$dir"; find . -print0 | cpio -o --quiet -0 -H newc) > "$work/initramfs"
    args+=(-kernel "$2" -initrd "$work/initramfs" -append 'console=ttyS0 net.ifnames=0 panic=-1 loglevel=6')
else
    install -Dm644 "$2" "$work/esp/EFI/BOOT/BOOTX64.EFI"
    cp "${OVMF_VARS:?set OVMF_VARS}" "$work/vars.fd"
    args+=(-drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE:?set OVMF_CODE}"
           -drive "if=pflash,format=raw,file=$work/vars.fd" -drive "format=raw,file=fat:rw:$work/esp"
           -fw_cfg "name=opt/fsc/nd_port_e1000,string=$port")
fi
coproc VM { exec "${QEMU_BIN:-qemu-system-x86_64}" "${args[@]}"; }
vm_pid=$VM_PID
serial=${VM[0]}
end=$((SECONDS + 90))
log=$work/serial.log
carrier='[NET nd0]'
if [[ $mode = linux ]]; then carrier='[Linux eth0]'; fi
phase=initial
expect_phase() {
    if [[ $phase != "$1" ]]; then
        echo "Expected $1, got $phase at: $line" >&2
        exit 1
    fi
}
while (( SECONDS < end )) && IFS= read -r -t "$((end - SECONDS))" -u "$serial" line; do
    line=${line%$'\r'}
    printf '%s\n' "$line" >> "$log"
    if (( recovery )); then
        # Use the stack's events, not the test client's later status snapshot.
        # The client starts as soon as discovery settles; reject early traffic.
        case $line in
            *"$carrier link up mbps=1000"*)
                case $phase in
                    initial) set_link down; phase=disconnected ;;
                    reconnecting) phase=recovered ;;
                    *) echo "Unexpected carrier up in $phase" >&2; exit 1 ;;
                esac ;;
            *"$carrier link down"*)
                expect_phase disconnected
                set_link up
                phase=reconnecting ;;
            *"$carrier dhcp lease 10.0.2.15/24 router 10.0.2.2"*)
                # A lease acquired before the cut doesn't count. Require a
                # fresh bind, not just the address cached by the OS client.
                if [[ $phase = recovered ]]; then phase=traffic; fi ;;
            *'[ND0:e1000] arp gateway '*|*'[ND0:e1000] ping '*|*'[ND0:e1000] tcp connect '*|\
            *'packets received'*|*'/reply: OK'*)
                expect_phase traffic ;;
        esac
    fi
    case $line in
        *"Linux $model PASS"*|*'[ND] ALL PASS'*) break ;;
        *'Kernel panic'*|*'[PANIC]'*|*'[ND] FAIL'*|*'[ND] no network devices'*) break ;;
    esac
done
if [[ $mode = linux ]]; then
    grep -aE 'e1000|Linux eth0|carrier timeout|dhcp lease|packets received|lladdr|reply:' "$log"
    grep -aqF "Linux $model PASS" "$log"
else
    grep -aE '\[E1000\]|\[ND|\[NET nd0\]' "$log"
    grep -aqF "[E1000] $chip polling" "$log"
    grep -aiqF "mac $mac" "$log"
    for marker in 'link up mbps=1000' 'dhcp lease 10.0.2.15 router 10.0.2.2' 'arp gateway ' \
                  'ping summary 4/4' "tcp connect 10.0.2.2:$port" 'tcp bulk sent=262144 recv=262144 errors=0 ' 'TEST PASS'; do
        grep -aqF "[ND0:e1000] $marker" "$log"
    done
    # Both hardware rings must have wrapped, with no dropped frames.
    awk '/\[ND0:e1000\] driver rx=/ {split($3,r,"="); split($4,t,"=");
         if (r[2]+0 > 128 && t[2]+0 > 128 && $5 == "rxdrop=0" && $7 == "lost=0") ok=1}
         END {exit !ok}' "$log"
    grep -aqF "[ND0:e1000] stats link_flaps=$recovery nd_txdrop=0" "$log"
    grep -aqF '[ND] ALL PASS' "$log"
fi
if (( recovery )); then expect_phase traffic; fi
read -r -t 5 -u "$peer_fd" transfer
echo "$transfer"
[[ $transfer = "$(<"$work/expected") host_s "* ]]
echo "PASS: $mode $chip carrier cycles=$recovery DHCP, ARP, ping and verified 256 KiB each way"
