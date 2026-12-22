#!/bin/sh
# igc acceptance steps inside a busybox guest (shared by run_igc.sh and the
# multi-device hook).  Env: TESTS, IFACE (default: netdev of DEV_PCI or eth0),
# PORT (host bulk peer, via 10.0.2.2), IPORT (host iperf3 server, via
# 10.0.2.2; offload/rss), IPERF_S, SOAK_S, BULK_MB, IGC_KO (for reload).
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
# iperf3 to the host server: $1 = tag, rest = extra args (-R = host -> guest)
iperf() {
    t=$1; shift
    if [ -z "$IPORT" ] || ! command -v iperf3 >/dev/null; then say "$t skipped (no iperf3/IPORT)"; return; fi
    iperf3 -c 10.0.2.2 -p $IPORT -t ${IPERF_S:-5} -f m "$@" 2>&1 | sed "s/^/[$t] /"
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
# Offloads (ethtool -k/-K): throughput with everything on, everything off
# (software checksum/segmentation paths, content-checked bulk) and on again.
if has offload; then
    ethtool -k $IF | sed 's/^/[offload-k0] /'
    iperf iperf-on-tx
    iperf iperf-on-rx -R
    ethtool -K $IF tx off rx off tso off gso off gro off sg off rxhash off 2>&1 | sed 's/^/[offload-set-off] /'
    ethtool -k $IF | sed 's/^/[offload-koff] /'
    [ -n "$PORT" ] && bulk 1048576 bulk-nooffload
    iperf iperf-off-tx
    iperf iperf-off-rx -R
    ethtool -K $IF tx on rx on tso on gso on gro on sg on rxhash on 2>&1 | sed 's/^/[offload-set-on] /'
    ethtool -k $IF | sed 's/^/[offload-kon] /'
    [ -n "$PORT" ] && bulk 1048576 bulk-reoffload
    ping -c 3 -W 3 10.0.2.2 | sed 's/^/[ping-offload] /'
fi
# RSS / multi-queue: 4 parallel host -> guest flows must spread over >= 2 RX
# queues (needs >= 2 CPUs: igc uses min(4, cpus) queues).
if has rss; then
    ethtool -l $IF | sed 's/^/[rss-l] /'
    ethtool -x $IF 2>&1 | sed 's/^/[rss-x] /'
    ethtool -n $IF rx-flow-hash tcp4 2>&1 | sed 's/^/[rss-n] /'
    rssq() { ethtool -S $IF | sed -n 's/^ *\(rx_queue_[0-9]*\)_packets: /\1 /p'; }
    ethtool -S $IF | grep -E 'rx_queue_[0-9]+_packets' | sed 's/^/[rss-q0] /'
    rssq >/tmp/rss0
    iperf iperf-rss -R -P 4
    # The RSS key is random per boot, so 4 flows with nearby ports can all hash
    # to one queue.  Add flows from distant ports until two queues have traffic;
    # broken steering still leaves every flow on one queue.
    rss_used() {
        rssq | while read -r q n; do
            n0=$(sed -n "s/^$q //p" /tmp/rss0); [ $((n - n0)) -gt 50 ] && echo "$q"
        done | wc -l
    }
    if [ "$(wc -l </tmp/rss0)" -ge 2 ]; then
        for cport in 20011 24593 30223 37337 42043 47657 53987 61001; do
            [ "$(rss_used)" -ge 2 ] && break
            say "rss retry cport=$cport"
            IPERF_S=1 iperf iperf-rss-retry -R --cport $cport
        done
    fi
    ethtool -S $IF | grep -E 'rx_queue_[0-9]+_packets' | sed 's/^/[rss-q1] /'
    grep -E "$IF" /proc/interrupts | sed 's/^/[rss-irq] /'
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
