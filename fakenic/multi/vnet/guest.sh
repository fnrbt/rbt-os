# busybox sh: virtio-net acceptance steps for the multi-device boot (see host.sh).
say() { echo "[vnet] $*"; }
PORT=$(cat /etc/vnet_port 2>/dev/null)
NET=10.0.4; GW=$NET.2
IF=
for n in /sys/class/net/*; do
    case "$(readlink -f $n/device)" in */$DEV_PCI|*/$DEV_PCI/virtio*) IF=$(basename $n);; esac
done
[ -n "$IF" ] || { say "no interface for $DEV_PCI"; exit 1; }
DRV=$(basename "$(readlink -f /sys/class/net/$IF/device/driver)")
say "iface $IF driver=$DRV"
ip link set lo up
ip link set $IF up
i=0; while [ $i -lt 100 ] && [ "$(cat /sys/class/net/$IF/carrier 2>/dev/null)" != 1 ]; do sleep 0.1; i=$((i+1)); done
[ "$(cat /sys/class/net/$IF/carrier 2>/dev/null)" = 1 ] && say "carrier up after ${i}00ms"
udhcpc -i $IF -n -q -t 5 -s /bin/udhcpc.script 2>&1 | grep '\[dhcp\]'
ok=$(ping -c 5 -W 3 $GW 2>/dev/null | grep -c 'bytes from')
say "ping $ok/5"
if [ -n "$PORT" ]; then
    for n in 1048576; do
        dd if=/dev/urandom of=/tmp/vn_out bs=65536 count=$((n/65536)) 2>/dev/null
        { printf '%016x' $n; cat /tmp/vn_out; } | nc $GW $PORT >/tmp/vn_in
        say "bulk out_sha $(sha256sum /tmp/vn_out | cut -d' ' -f1) in_sha $(sha256sum /tmp/vn_in | cut -d' ' -f1) bytes $n got $(wc -c </tmp/vn_in)"
        rm -f /tmp/vn_in /tmp/vn_out
    done
fi
