#!/bin/sh
# Guest side of the fakewifi Linux oracle (busybox sh).  Runs the shared
# acceptance steps (/bin/steps.sh) between its own checks.  Results are
# "[o] <name> OK|FAIL <detail>" lines, judged by oracle_verdict.py.
o() { echo "[o] $*"; }

o kernel OK "$(uname -r)"
D=
for d in /sys/bus/pci/devices/*; do
    [ "$(cat "$d/vendor"):$(cat "$d/device")" = "0x${PCI_ID%:*}:0x${PCI_ID#*:}" ] && D=$d
done
[ -n "$D" ] || { o pci FAIL "$PCI_ID not found"; exit 0; }
o pci OK "id=$PCI_ID slot=$(basename "$D") class=$(cat "$D/class") rev=$(cat "$D/revision")"

sh /bin/steps.sh

# ---- after the steps (the last one reloads the driver)
IF=
for n in "$D"/net/*; do [ -d "$n/phy80211" ] && IF=$(basename "$n"); done
drv=$(basename "$(readlink "$D/driver")")
if [ "$drv" = "$DRIVER" ] && [ -n "$IF" ]; then o bound OK "driver=$drv iface=$IF"
else o bound FAIL "driver=$drv iface=$IF"; exit 0; fi
o mac OK "$(cat "/sys/class/net/$IF/address")"

# Checksummed data: the peer sends a pattern with its Adler-32; sending the same
# bytes back makes the peer check the uplink.  The host compares the SHA-256.
N=2000000
data() {
    killall wpa_supplicant 2>/dev/null; sleep 1
    ip link set "$IF" up || { echo "link up"; return 1; }
    printf 'ctrl_interface=/var/run/wpa_supplicant\nnetwork={\nssid="fsc-wpa2"\npsk="fsc-passphrase"\nkey_mgmt=WPA-PSK\n}\n' >/tmp/o.conf
    wpa_supplicant -B -D nl80211 -i "$IF" -c /tmp/o.conf >/dev/null || { echo "wpa_supplicant"; return 1; }
    i=0
    until wpa_cli -i "$IF" status 2>/dev/null | grep -qx 'wpa_state=COMPLETED'; do
        i=$((i + 1)); [ $i -lt 60 ] || { echo "not associated"; return 1; }
        sleep 1
    done
    udhcpc -i "$IF" -n -q -t 10 -T 2 -s /bin/udhcpc.script >/dev/null 2>&1 || { echo "no lease"; return 1; }
    # 'C'/'U' + little-endian byte count (2000000 = 0x001e8480)
    { printf 'C\200\204\036\000'; sleep 30; } | timeout 60 nc 10.0.2.2 "$PORT" >/tmp/down
    [ "$(wc -c </tmp/down)" = $((N + 4)) ] || { echo "downlink $(wc -c </tmp/down) bytes"; return 1; }
    { printf 'U\200\204\036\000'; cat /tmp/down; sleep 30; } | timeout 60 nc 10.0.2.2 "$PORT" >/tmp/up
    echo "bytes=$N sha256=$(head -c $N /tmp/down | sha256sum | cut -d' ' -f1) up=$(od -An -tx1 /tmp/up | tr -d ' \n')"
}
if r=$(data); then o data OK "$r"; else o data FAIL "$r"; fi

grep "$DRIVER" /proc/interrupts | while read -r l; do echo "[irq] $l"; done
o taint OK "$(cat /proc/sys/kernel/tainted)"
o done OK
