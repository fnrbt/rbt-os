#!/bin/sh
# igc acceptance steps inside a busybox guest (shared by run_igc.sh and the
# multi-device hook).  Env: TESTS, IFACE (default: netdev of DEV_PCI or eth0),
# PORT (host bulk peer, via 10.0.2.2), SOAK_S, BULK_MB, IGC_KO (for reload).
# Prints "[igc] ..." / "[<tag>] ..." lines; never powers off.
TESTS="${TESTS:-link ethtool net bulk selftest stats}"
SOAK_S="${SOAK_S:-60}"; BULK_MB="${BULK_MB:-4}"
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
say() { echo "[igc] $*"; }
find_if() {
    if [ -n "$DEV_PCI" ]; then
        for n in /sys/class/net/*; do
            case "$(readlink -f $n/device)" in */$DEV_PCI) basename $n; return;; esac
        done
    fi
    echo eth0
}
up_wait() {
    i=0; while [ $i -lt $1 ]; do
        [ "$(cat /sys/class/net/$IF/carrier 2>/dev/null)" = 1 ] && { say "carrier up after ${i}00ms"; return 0; }
        sleep 0.1; i=$((i+1)); done
    say "carrier timeout"; return 1; }
ipcfg() { ip addr add 10.0.2.15/24 dev $IF 2>/dev/null; ip route add default via 10.0.2.2 2>/dev/null; }
bulk() {  # $1 = bytes, $2 = tag
    dd if=/dev/urandom of=/tmp/igc_out bs=65536 count=$(($1/65536)) 2>/dev/null
    T0=$(cut -d' ' -f1 /proc/uptime)
    { printf '%016x' $1; cat /tmp/igc_out; } | nc 10.0.2.2 $PORT >/tmp/igc_in
    T1=$(cut -d' ' -f1 /proc/uptime)
    say "$2 out_sha $(sha256sum /tmp/igc_out | cut -d' ' -f1) in_sha $(sha256sum /tmp/igc_in | cut -d' ' -f1) bytes $1 got $(wc -c </tmp/igc_in) guest_s $T0-$T1"
    rm -f /tmp/igc_in /tmp/igc_out
}
IF="${IFACE:-$(find_if)}"
D=$(readlink -f /sys/class/net/$IF/device)
say "iface $IF pci $(basename "$D") driver=$(basename "$(readlink $D/driver)") cpus=$(grep -c ^processor /proc/cpuinfo)"
grep -E "$IF|igc" /proc/interrupts | sed 's/^/[irq] /'
ip link set lo up
ip link set $IF up
up_wait 150
say "link operstate=$(cat /sys/class/net/$IF/operstate) speed=$(cat /sys/class/net/$IF/speed) duplex=$(cat /sys/class/net/$IF/duplex)"
if has ethtool; then
    ethtool $IF | sed 's/^/[ethtool] /'
    ethtool -i $IF | sed 's/^/[ethtool-i] /'
    ethtool -a $IF | sed 's/^/[ethtool-a] /'
    ethtool --show-eee $IF 2>&1 | sed 's/^/[ethtool-eee] /'
    ethtool -l $IF | sed 's/^/[ethtool-l] /'
    ethtool -T $IF 2>&1 | sed 's/^/[ethtool-T] /'
    ethtool -e $IF length 64 | sed 's/^/[ethtool-e] /'
fi
if has net; then
    ipcfg
    ping -c 5 -W 3 10.0.2.2 | sed 's/^/[ping] /'
    ping -c 3 -s 1400 -W 3 10.0.2.2 | sed 's/^/[ping-big] /'
fi
has bulk && [ -n "$PORT" ] && bulk $((BULK_MB*1048576)) bulk
has stats && ethtool -S $IF | sed 's/^/[stats1] /'
if has selftest; then
    ethtool -t $IF offline 2>&1 | sed 's/^/[selftest] /'
    up_wait 150
    has net && { ipcfg; ping -c 3 -W 3 10.0.2.2 | sed 's/^/[ping-after-test] /'; }
fi
if has soak; then
    say "soak ${SOAK_S}s"
    ping -i 0.2 -q -w $SOAK_S 10.0.2.2 | sed 's/^/[soak] /' &
    j=0; while [ $j -lt $((SOAK_S/20)) ]; do bulk 1048576 soak-bulk; sleep 10; j=$((j+1)); done
    wait
fi
if has stats; then
    ethtool -S $IF | sed 's/^/[stats2] /'
    ip -s link show $IF | sed 's/^/[ipstats] /'
fi
if has reload; then
    ip link set $IF down
    rmmod igc && say "rmmod ok"
    insmod ${IGC_KO:-/mods/igc.ko} && say "insmod ok"
    sleep 1
    IF=$(find_if)
    ip link set $IF up
    up_wait 150 && say "reload link up"
    has net && { ipcfg; ping -c 3 -W 3 10.0.2.2 | sed 's/^/[ping-reload] /'; }
fi
grep -E "$IF|igc" /proc/interrupts | sed 's/^/[irq] /'
say "guest-done"
