#!/bin/busybox sh
set -eu
/bin/busybox --install -s /bin
export PATH=/bin
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs dev /dev
printf '8\n' >/proc/sys/kernel/printk
printf 'on\n' >/proc/sys/kernel/printk_devkmsg
fail() { printf '<3>HV-FOCUS-FAIL %s\n' "$*" >/dev/kmsg; exit 1; }
while read -r mod; do
    grep -q "^${mod%.ko} " /proc/modules || insmod "/$mod" || fail "load $mod"
done </load
id=
for opt in $(cat /proc/cmdline); do
    case "$opt" in focus_id=0|focus_id=1) id=${opt#*=} ;; esac
done
if [ -n "$id" ]; then
    exec /hvtest.sh "$id" oracle
fi
for addr in /sys/class/net/*/address; do
    case "$(cat "$addr")" in
        52:54:00:12:34:56) id=0 ;;
        52:54:00:12:34:57) id=1 ;;
        *) continue ;;
    esac
    iface=${addr%/address}; iface=${iface##*/}
    break
done
[ -n "$id" ] || fail 'guest network identity'
subnet=$((100 + id)); peer=$((101 - id))
ip link set "$iface" up
ip addr add "10.0.$subnet.2/24" dev "$iface"
ip route add "10.0.$peer.2/32" dev "$iface"
(
    while :; do
        if ping -c 1 -W 1 "10.0.$peer.2" >/dev/null 2>&1; then
            printf '<3>HV-FOCUS-FAIL foreign guest reachable\n' >/dev/kmsg
            exit 1
        fi
        printf '<6>HV-NET-ISOLATED id=%s\n' "$id" >/dev/kmsg
        sleep 1
    done
) &
exec /hvtest.sh "$id" managed
