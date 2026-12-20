#!/usr/bin/env bash
# Same NIC, subnet, MAC, and content-checked TCP transfer in both guests.
# Default: 82540EM (e1000). Select 82574L with E1000_MODEL=e1000e in both legs.
#   bash scripts/test_e1000.sh linux VMLINUZ DRIVER.KO[.zst] STATIC_BUSYBOX
#   OVMF_CODE=... OVMF_VARS=... bash scripts/test_e1000.sh os BOOTX64.EFI
# Set QEMU_BIN to select a KVM-enabled QEMU with user networking.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
mode=${1:-}
if ! [[ ($mode = linux && $# = 4) || ($mode = os && $# = 2) ]]; then
    echo "usage: [E1000_MODEL=e1000|e1000e] $0 linux VMLINUZ DRIVER.KO[.zst] STATIC_BUSYBOX | os BOOTX64.EFI" >&2
    exit 2
fi
model=${E1000_MODEL:-e1000}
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
      -netdev user,id=lan,net=10.0.2.0/24 -device "$model,netdev=lan,addr=07.0,romfile=,mac=$mac")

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
    echo "$model 0x$id $mac" > "$dir/nic"
    cat > "$dir/lease" <<'SH'
#!/bin/sh
set -e
if [ "$1" = bound ]; then
    [ "$ip" = 10.0.2.15 ] && [ "$router" = 10.0.2.2 ] || exit 1
    ip addr add "$ip/24" dev "$interface"
    echo "dhcp lease $ip router $router" > /lease.log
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
read -r model id mac < /nic
insmod "/$model.ko"
net=/sys/class/net/eth0
[ "$(basename "$(readlink "$net/device/driver")")" = "$model" ]
[ "$(cat "$net/device/vendor")" = 0x8086 ]
[ "$(cat "$net/device/device")" = "$id" ]
[ "$(cat "$net/address")" = "$mac" ]
ip link set eth0 up
udhcpc -i eth0 -s /lease -T 2 -t 5 -n -q
cat /lease.log
[ "$(cat "$net/speed")" = 1000 ]
[ "$(cat "$net/duplex")" = full ]
echo "$model 8086:${id#0x} mac $mac link 1000/full"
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
while (( SECONDS < end )) && IFS= read -r -t "$((end - SECONDS))" -u "$serial" line; do
    line=${line%$'\r'}
    printf '%s\n' "$line" >> "$log"
    case $line in
        *"Linux $model PASS"*|*'[ND] ALL PASS'*) break ;;
        *'Kernel panic'*|*'[PANIC]'*|*'[ND] FAIL'*|*'[ND] no network devices'*) break ;;
    esac
done
if [[ $mode = linux ]]; then
    grep -aE 'e1000|dhcp lease|packets received|lladdr|reply:' "$log"
    grep -aqF "Linux $model PASS" "$log"
else
    grep -aE '\[E1000\]|\[ND' "$log"
    grep -aqF "[E1000] $chip polling" "$log"
    grep -aiqF "mac $mac" "$log"
    for marker in 'link up mbps=1000' 'dhcp lease 10.0.2.15 router 10.0.2.2' 'arp gateway ' \
                  'ping summary 4/4' 'tcp bulk sent=262144 recv=262144 errors=0 ' 'TEST PASS'; do
        grep -aqF "[ND0:e1000] $marker" "$log"
    done
    # Both hardware rings must have wrapped, with no dropped frames.
    awk '/\[ND0:e1000\] driver rx=/ {split($3,r,"="); split($4,t,"=");
         if (r[2]+0 > 128 && t[2]+0 > 128 && $5 == "rxdrop=0" && $7 == "lost=0") ok=1}
         END {exit !ok}' "$log"
    grep -aqF '[ND0:e1000] stats link_flaps=0 nd_txdrop=0' "$log"
    grep -aqF '[ND] ALL PASS' "$log"
fi
read -r -t 5 -u "$peer_fd" transfer
echo "$transfer"
[[ $transfer = "$(<"$work/expected") host_s "* ]]
echo "PASS: $mode $chip DHCP, ARP, ping and verified 256 KiB each way"
