#!/bin/sh
# Guest side of the fakewifi acceptance run (busybox sh).  Markers:
#   [wifi] <test> PASS|FAIL <detail>   consumed by iwl_verdict.py
t() { echo "[wifi] $*"; }
ls /mods | tr '\n' ' ' | sed 's/^/[iwl] mods: /'; echo
for m in libarc4 cfg80211 mac80211 ccm cmac; do
    [ -r /mods/$m.ko ] && { insmod /mods/$m.ko 2>&1 | sed "s/^/[iwl] insmod $m: /"; }
done
insmod /mods/iwlwifi.ko $MODPARAMS 2>&1 | sed 's/^/[iwl] insmod iwlwifi: /'
insmod /mods/iwlmvm.ko 2>&1 | sed 's/^/[iwl] insmod iwlmvm: /'
cat /proc/modules | cut -d' ' -f1 | tr '\n' ' ' | sed 's/^/[iwl] loaded: /'; echo
for d in /sys/bus/pci/devices/*; do echo "[iwl] pci $(basename $d) $(cat $d/vendor):$(cat $d/device) class $(cat $d/class) drv $(basename $(readlink $d/driver) 2>/dev/null)"; done
IF=""
for i in $(seq 1 40); do
    for d in /sys/class/net/*; do
        [ -d "$d/wireless" ] || [ -d "$d/phy80211" ] && IF=$(basename "$d")
    done
    [ -n "$IF" ] && break
    sleep 1
done
if [ -n "$IF" ]; then t "probe PASS iface=$IF"; else t "probe FAIL no wireless netdev"; fi
case " $TESTS " in *" up "*)
    if [ -n "$IF" ] && ip link set "$IF" up; then
        sleep 2
        t "up PASS $(cat /sys/class/net/$IF/operstate)"
    else t "up FAIL"; fi
    iw dev 2>&1 | sed 's/^/[iw] /'
    iw phy 2>&1 | head -80 | sed 's/^/[iwphy] /'
;; esac
case " $TESTS " in *" scan "*)
    if [ -n "$IF" ]; then
        out=$(iw dev "$IF" scan 2>&1); rc=$?
        echo "$out" | grep -E "^BSS|SSID:|freq:|signal:|RSN|capability" | sed 's/^/[scan] /'
        n=$(echo "$out" | grep -c "^BSS")
        miss=""
        for e in $SCAN_EXPECT; do echo "$out" | grep -q "SSID: $e\$" || miss="$miss $e"; done
        if [ $rc -eq 0 ] && [ "$n" -gt 0 ] && [ -z "$miss" ]; then t "scan PASS bss=$n"; else t "scan FAIL rc=$rc bss=$n missing:$miss"; fi
    fi
;; esac

# ---- connect: wpa_supplicant to $SSID with $KEYMGMT ($PSK), DHCP, ping, bulk TCP
connect() {   # name ssid keymgmt psk [extra network lines]
    name=$1; ssid=$2; km=$3; psk=$4; extra=$5
    killall wpa_supplicant 2>/dev/null; sleep 1
    {
        echo "ctrl_interface=/var/run/wpa_supplicant"
        echo "network={"
        echo "  ssid=\"$ssid\""
        echo "  key_mgmt=$km"
        [ -n "$psk" ] && echo "  psk=\"$psk\""
        [ -n "$psk" ] && [ "$km" = SAE ] && echo "  sae_password=\"$psk\""
        [ -n "$extra" ] && echo "$extra"
        echo "  scan_ssid=1"
        echo "}"
    } > /tmp/wpa.conf
    [ "$km" = SAE ] && sed -i '/^  psk=/d' /tmp/wpa.conf
    wpa_supplicant -B -i "$IF" -c /tmp/wpa.conf -f /tmp/wpa.log -dd >/dev/null 2>&1
    st=""
    for i in $(seq 1 60); do
        st=$(wpa_cli -i "$IF" status 2>/dev/null | sed -n 's/^wpa_state=//p')
        [ "$st" = COMPLETED ] && break
        sleep 1
    done
    wpa_cli -i "$IF" status 2>&1 | sed "s/^/[$name] /"
    if [ "$st" != COMPLETED ]; then
        t "$name FAIL wpa_state=$st"
        grep -E "CTRL-EVENT|SME|WPA:|SAE|Authentication|Association" /tmp/wpa.log | tail -40 | sed "s/^/[$name-log] /"
        return 1
    fi
    t "$name-assoc PASS"
    ip addr flush dev "$IF"
    if udhcpc -i "$IF" -n -q -t 10 -T 2 -s /bin/udhcpc.script >/tmp/dhcp.log 2>&1; then
        t "$name-dhcp PASS $(ip -4 addr show $IF | sed -n 's/.*inet \([0-9./]*\).*/\1/p')"
    else
        t "$name-dhcp FAIL"; cat /tmp/dhcp.log | sed "s/^/[$name-dhcp] /"; return 1
    fi
    if ping -c 5 -W 3 10.0.2.2 >/tmp/ping.log 2>&1; then t "$name-ping PASS $(tail -1 /tmp/ping.log)"
    else t "$name-ping FAIL"; cat /tmp/ping.log | sed "s/^/[$name-ping] /"; fi
    # busybox nc exits on stdin EOF: keep stdin open until the peer closes
    t0=$(date +%s)
    n=$({ printf R; sleep 120; } | timeout 120 nc 10.0.2.2 $PORT 2>/tmp/nc.err | wc -c)
    echo "[$name-tcp] rx $n bytes in $(( $(date +%s) - t0 )) s $(cat /tmp/nc.err)"
    if [ "$n" = 4000000 ]; then t "$name-tcp-rx PASS $n bytes"
    else t "$name-tcp-rx FAIL $n bytes"; grep -E "^(Ip|Tcp):" /proc/net/snmp | sed "s/^/[$name-snmp] /"; fi
    t0=$(date +%s)
    { printf T; head -c 2000000 /dev/zero; sleep 120; } | timeout 120 nc 10.0.2.2 $PORT >/tmp/up.log 2>&1
    r=$(cat /tmp/up.log)
    echo "[$name-tcp] tx reply '$r' in $(( $(date +%s) - t0 )) s"
    [ "$r" = 2000000 ] && t "$name-tcp-tx PASS $r bytes" || t "$name-tcp-tx FAIL got '$r'"
    iw dev "$IF" link 2>&1 | sed "s/^/[$name-link] /"
    iw dev "$IF" station dump 2>&1 | grep -E "packets|bitrate|signal|retries|failed" | sed "s/^/[$name-sta] /"
    return 0
}
case " $TESTS " in *" open "*) [ -n "$IF" ] && connect open fsc-open NONE "" ;; esac
case " $TESTS " in *" wpa2 "*) [ -n "$IF" ] && connect wpa2 fsc-wpa2 WPA-PSK fsc-passphrase ;; esac
case " $TESTS " in *" wpa3 "*) [ -n "$IF" ] && connect wpa3 fsc-wpa3 SAE fsc-sae-password "  ieee80211w=2" ;; esac
killall wpa_supplicant 2>/dev/null
