#!/bin/sh
# Guest side of the fakenic Linux oracle.  Loads the distro modules, checks
# identity, MAC, interrupt delivery and TX/RX by hand ("[t] <name> OK|FAIL ..."
# lines), then runs the driver's shared acceptance steps (/bin/steps.sh).
# Env from init: DRIVER PCI_ID WANT_MAC WANT_IRQ MODS TESTS PORT ...
GW=10.0.2.2
say() { echo "[t] $*"; }
check() {  # $1 = name, $2 = detail, rest = test expression
    n=$1; d=$2; shift 2
    if "$@"; then say "$n OK $d"; else say "$n FAIL $d"; fi
}

echo "[t-info] kernel $(uname -r)"
D=
for d in /sys/bus/pci/devices/*; do
    id="$(cat "$d/vendor"):$(cat "$d/device")"
    [ "$id" = "0x${PCI_ID%:*}:0x${PCI_ID#*:}" ] && D=$d
done
if [ -z "$D" ]; then say "pci FAIL $PCI_ID not found"; exit 0; fi
check pci "$(basename "$D") $PCI_ID class=$(cat "$D/class") rev=$(cat "$D/revision")" [ "$(cat "$D/class")" = 0x020000 ]

for m in $MODS; do insmod "/mods/$m.ko" || say "insmod FAIL $m"; done
IF=
i=0; while [ $i -lt 50 ]; do
    IF=$(ls "$D/net" 2>/dev/null | head -n 1)
    [ -n "$IF" ] && break
    sleep 0.1; i=$((i+1)); done
drv=$(basename "$(readlink "$D/driver" 2>/dev/null)" 2>/dev/null)
if [ -z "$IF" ] || [ "$drv" != "$DRIVER" ]; then say "bind FAIL driver=${drv:-none} netdev=${IF:-none}"; exit 0; fi
say "bind OK driver=$drv netdev=$IF"
# Unsigned, forced or out-of-tree modules would set a taint bit.
check taint "tainted=$(cat /proc/sys/kernel/tainted)" [ "$(cat /proc/sys/kernel/tainted)" = 0 ]
mac=$(cat "/sys/class/net/$IF/address")
check mac "$mac want=$WANT_MAC" [ "$mac" = "$WANT_MAC" ]

ip link set lo up
ip link set "$IF" up
i=0; while [ $i -lt 150 ] && [ "$(cat "/sys/class/net/$IF/carrier" 2>/dev/null)" != 1 ]; do sleep 0.1; i=$((i+1)); done
check carrier "after ${i}00ms" [ "$(cat "/sys/class/net/$IF/carrier" 2>/dev/null)" = 1 ]

# Interrupt mode as the PCI core sees it, and per-vector counts from
# /proc/interrupts.
modes=$(cat "$D"/msi_irqs/* 2>/dev/null | sort -u | tr '\n' ' ')
irqs=$(ls "$D/msi_irqs" 2>/dev/null); [ -n "$irqs" ] || { irqs=$(cat "$D/irq"); modes=intx; }
irq_counts() {
    for q in $irqs; do
        awk -v q="$q:" 'NR==1 {n=NF} $1==q {s=0; for (i=2; i<=n+1; i++) s+=$i; print q s}' /proc/interrupts
    done | tr '\n' ' '
}
total() { t=0; for x in $1; do t=$((t + ${x#*:})); done; echo $t; }
stat() { cat "/sys/class/net/$IF/statistics/$1"; }
ip addr add 10.0.2.15/24 dev "$IF"
before=$(irq_counts); tx0=$(stat tx_packets); rx0=$(stat rx_packets)
out=$(ping -c 10 -W 3 $GW)
after=$(irq_counts); tx1=$(stat tx_packets); rx1=$(stat rx_packets)
echo "$out" | sed 's/^/[t-ping] /'
got=$(echo "$out" | sed -n 's/^10 packets transmitted, \([0-9]*\) .*/\1/p')
check ping "$got/10 replies from $GW" [ "$got" = 10 ]
check rings "tx=$((tx1-tx0)) rx=$((rx1-rx0))" [ $((tx1-tx0)) -ge 10 -a $((rx1-rx0)) -ge 10 ]
check irq-mode "mode=${modes% } vectors=$(echo $irqs | wc -w)" [ "${modes% }" = "$WANT_IRQ" ]
check irq-delivery "before=[${before% }] after=[${after% }]" [ $(($(total "$after") - $(total "$before"))) -ge 10 ]

IFACE=$IF sh /bin/steps.sh
