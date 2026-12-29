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
case " $TESTS " in *" cold-rfkill "*)
    # This guest has one radio. Probe must publish it before the switch opens.
    hard=$(cat /sys/class/rfkill/rfkill*/hard 2>/dev/null)
    refused=0
    if [ -n "$IF" ] && ! ip link set "$IF" up 2>/dev/null; then refused=1; fi
    echo "[ctl] rfkill off"
    for i in $(seq 1 10); do
        now=$(cat /sys/class/rfkill/rfkill*/hard 2>/dev/null)
        [ "$now" = 0 ] && break
        sleep 1
    done
    if [ "$hard" = 1 ] && [ "$refused" = 1 ] && [ "$now" = 0 ]; then
        t "cold-rfkill PASS hard-blocked at boot, up refused, switch cleared"
    else t "cold-rfkill FAIL hard=$hard refused=$refused released hard=$now"; fi
;; esac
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

# ---- assoc: wpa_supplicant to $SSID with $KEYMGMT ($PSK) until COMPLETED
wstate() { wpa_cli -i "$IF" status 2>/dev/null | sed -n 's/^wpa_state=//p'; }
wbssid() { wpa_cli -i "$IF" status 2>/dev/null | sed -n 's/^bssid=//p'; }
ctl() { echo "[ctl] $*"; sleep 3; }      # handed to the model by the harness (HMP qom-set ctl)
gwping() { ping -c ${1:-3} -W 3 10.0.2.2 2>/dev/null | sed -n 's/.* \([0-9]*\) packets received.*/\1/p'; }
assoc() {   # name ssid keymgmt psk [extra network lines]
    name=$1; ssid=$2; km=$3; psk=$4; extra=$5
    killall wpa_supplicant 2>/dev/null; sleep 1
    rm -f /tmp/wpa.log      # -f appends: keep each association's log separate
    {
        echo "ctrl_interface=/var/run/wpa_supplicant"
        [ -n "${SAE_PWE:-}" ] && echo "sae_pwe=$SAE_PWE"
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
    return 0
}
dhcp() {   # name
    ip addr flush dev "$IF"
    udhcpc -i "$IF" -n -q -t 10 -T 2 -s /bin/udhcpc.script >/tmp/dhcp.log 2>&1
}

# ---- connect: assoc, DHCP, ping, bulk TCP
connect() {   # name ssid keymgmt psk [extra network lines]
    assoc "$@" || return 1
    ip addr flush dev "$IF"
    if udhcpc -i "$IF" -n -q -t 10 -T 2 -s /bin/udhcpc.script >/tmp/dhcp.log 2>&1; then
        t "$name-dhcp PASS $(ip -4 addr show $IF | sed -n 's/.*inet \([0-9./]*\).*/\1/p')"
    else
        t "$name-dhcp FAIL"; cat /tmp/dhcp.log | sed "s/^/[$name-dhcp] /"; return 1
    fi
    if ping -c 5 -W 3 10.0.2.2 >/tmp/ping.log 2>&1; then t "$name-ping PASS $(tail -1 /tmp/ping.log)"
    else t "$name-ping FAIL"; cat /tmp/ping.log | sed "s/^/[$name-ping] /"; fi
    # busybox nc exits on stdin EOF and not on peer close: keep stdin open TCP_S
    # seconds (4 MB takes a few seconds under TCG; the peer logs what it saw)
    t0=$(date +%s)
    n=$({ printf R; sleep ${TCP_S:-30}; } | timeout 120 nc 10.0.2.2 $PORT 2>/tmp/nc.err | wc -c)
    echo "[$name-tcp] rx $n bytes in $(( $(date +%s) - t0 )) s $(cat /tmp/nc.err)"
    if [ "$n" = 4000000 ]; then t "$name-tcp-rx PASS $n bytes"
    else t "$name-tcp-rx FAIL $n bytes"; grep -E "^(Ip|Tcp):" /proc/net/snmp | sed "s/^/[$name-snmp] /"; fi
    t0=$(date +%s)
    { printf T; head -c 2000000 /dev/zero; sleep ${TCP_S:-30}; } | timeout 120 nc 10.0.2.2 $PORT >/tmp/up.log 2>&1
    r=$(cat /tmp/up.log)
    echo "[$name-tcp] tx reply '$r' in $(( $(date +%s) - t0 )) s"
    [ "$r" = 2000000 ] && t "$name-tcp-tx PASS $r bytes" || t "$name-tcp-tx FAIL got '$r'"
    iw dev "$IF" link 2>&1 | sed "s/^/[$name-link] /"
    iw dev "$IF" station dump 2>&1 | grep -E "packets|bitrate|signal|retries|failed" | sed "s/^/[$name-sta] /"
    return 0
}
case " $TESTS " in *" auth-recovery "*)
    . /bin/auth_recovery.sh
    if [ -n "$IF" ] && auth_recovery "$IF" /bin/udhcpc.script; then
        t "auth-recovery PASS Linux WPA2 wrong-key recovery and WPA3 remote deauth recovery"
    else t "auth-recovery FAIL"; fi
;; esac
case " $TESTS " in *" open "*) [ -n "$IF" ] && connect open fsc-open NONE "" ;; esac
case " $TESTS " in *" wpa2 "*) [ -n "$IF" ] && connect wpa2 fsc-wpa2 WPA-PSK fsc-passphrase ;; esac
case " $TESTS " in *" wpa3 "*) [ -n "$IF" ] && connect wpa3 fsc-wpa3 SAE fsc-sae-password "  ieee80211w=2" ;; esac
# HE on 5 GHz: WPA2 BSS on ch 36 (HT + VHT + HE elements); both directions must run
# HE-MCS: RX = the AP's HE data, TX = the rate firmware rate scaling reports
case " $TESTS " in *" he "*) [ -n "$IF" ] && {
    if assoc he fsc-wpa2 WPA-PSK fsc-passphrase && dhcp he; then
        gwping 5 >/dev/null
        l=$(iw dev "$IF" link 2>&1)
        echo "$l" | grep -E "freq|bitrate" | sed 's/^/[he-link] /'
        g=$(wpa_cli -i "$IF" status 2>/dev/null | sed -n 's/^wifi_generation=//p')
        if echo "$l" | grep -q "rx bitrate:.*HE-MCS" && echo "$l" | grep -q "tx bitrate:.*HE-MCS" && [ "$g" = 6 ]; then
            t "he PASS wifi_generation=$g, rx+tx HE-MCS"
        else t "he FAIL wifi_generation=${g:-?}, $(echo "$l" | grep -c HE-MCS) HE-MCS lines"; fi
    else t "he FAIL association"; fi
}; ;; esac

# WPA3-SAE hash-to-element only (sae_pwe=1) on the 6 GHz BSS, PMF required
case " $TESTS " in *" h2e "*) [ -n "$IF" ] && {
    if SAE_PWE=1 connect h2e fsc-6g SAE fsc-sae-password "  ieee80211w=2"; then
        f=$(wpa_cli -i "$IF" status 2>/dev/null | sed -n 's/^freq=//p')
        if wpa_cli -i "$IF" status 2>/dev/null | grep -qx 'sae_h2e=1' && [ "${f:-0}" -ge 5925 ]; then
            t "h2e-pwe PASS (hash-to-element, 6 GHz)"
        else t "h2e-pwe FAIL no H2E / 6 GHz evidence"; fi
        grep -E "H2E|SAE: .*group" /tmp/wpa.log | head -4 | sed 's/^/[h2e-log] /'
    fi
}; ;; esac
killall wpa_supplicant 2>/dev/null

# ---- (e) roam: two fsc-roam APs (2.4 GHz strong, 5 GHz weak); the strong one goes
# silent -> firmware beacon-loss notification -> mac80211 connection loss -> the
# supplicant reassociates with the other BSS
case " $TESTS " in *" roam "*) [ -n "$IF" ] && {
    if assoc roam fsc-roam WPA-PSK fsc-passphrase && dhcp roam; then
        b1=$(wbssid)
        ctl "ap $b1 off"
        t0=$(date +%s); b2=$b1; st=""
        while [ $(( $(date +%s) - t0 )) -lt 60 ]; do
            b2=$(wbssid); st=$(wstate)
            [ "$st" = COMPLETED ] && [ -n "$b2" ] && [ "$b2" != "$b1" ] && break
            sleep 1
        done
        n=$(gwping 5)
        if [ "$st" = COMPLETED ] && [ "$b2" != "$b1" ] && [ "${n:-0}" -ge 3 ]; then
            t "roam PASS $b1 -> $b2 in $(( $(date +%s) - t0 )) s, ping $n/5"
        else t "roam FAIL state=$st $b1 -> $b2 ping ${n:-0}/5"; fi
        dmesg | grep -iE "beacon|connection loss|disassoc|deauth|authenticate" | tail -8 | sed 's/^/[roam-log] /'
        ctl "ap $b1 on"
    else t "roam FAIL initial association"; fi
}; ;; esac

# ---- (e) reconnect: the AP deauthenticates us (reason 2) -> supplicant reconnects
case " $TESTS " in *" reconnect "*) [ -n "$IF" ] && {
    if assoc reconnect fsc-wpa2 WPA-PSK fsc-passphrase && dhcp reconnect; then
        # earlier tests leave deauth lines behind: only a new one counts
        nd=$(dmesg | grep -c "deauthenticated from")
        ctl "ap fsc-wpa2 deauth 2"
        t0=$(date +%s); seen=0; st=""
        while [ $(( $(date +%s) - t0 )) -lt 60 ]; do
            st=$(wstate); [ "$st" != COMPLETED ] && seen=1
            [ $seen = 1 ] && [ "$st" = COMPLETED ] && break
            [ "$(dmesg | grep -c "deauthenticated from")" -gt "$nd" ] && seen=1
            sleep 1
        done
        n=$(gwping 5)
        if [ "$st" = COMPLETED ] && [ "${n:-0}" -ge 3 ] && [ "$(dmesg | grep -c "deauthenticated from")" -gt "$nd" ]; then
            t "reconnect PASS after $(( $(date +%s) - t0 )) s, ping $n/5"
        else t "reconnect FAIL state=$st seen=$seen ping ${n:-0}/5"; fi
        dmesg | grep -iE "deauth|authenticat|associat" | tail -6 | sed 's/^/[reconnect-log] /'
    else t "reconnect FAIL initial association"; fi
}; ;; esac

# ---- (e) disassoc: the AP disassociates us (reason 8) -> supplicant reassociates
case " $TESTS " in *" disassoc "*) [ -n "$IF" ] && {
    if assoc disassoc fsc-wpa2 WPA-PSK fsc-passphrase && dhcp disassoc; then
        na=$(dmesg | grep -c "wlan0: associated")
        ctl "ap fsc-wpa2 disassoc 8"
        t0=$(date +%s); st=""
        # wpa_state stays COMPLETED for a moment after the disassoc: wait for a
        # *new* association plus the 4-way handshake before pinging
        while [ $(( $(date +%s) - t0 )) -lt 60 ]; do
            st=$(wstate)
            [ "$(dmesg | grep -c "wlan0: associated")" -gt "$na" ] && [ "$st" = COMPLETED ] && break
            sleep 1
        done
        sleep 1
        n=$(gwping 5)
        if dmesg | grep -q "disassociated from" && [ "$st" = COMPLETED ] && [ "${n:-0}" -ge 3 ]; then
            t "disassoc PASS reassociated after $(( $(date +%s) - t0 )) s, ping $n/5"
        else t "disassoc FAIL state=$st ping ${n:-0}/5"; fi
        dmesg | grep -iE "disassoc|associat" | tail -4 | sed 's/^/[disassoc-log] /'
    else t "disassoc FAIL initial association"; fi
}; ;; esac

# ---- (e) unprot: WPA3 + PMF required; the AP sends an *unprotected* deauth: mac80211
# must drop it, start an SA Query (answered by the AP) and stay associated
case " $TESTS " in *" unprot "*) [ -n "$IF" ] && {
    if assoc unprot fsc-wpa3 SAE fsc-sae-password "  ieee80211w=2" && dhcp unprot; then
        b1=$(wbssid)
        nd=$(dmesg | grep -c "deauthenticated from $b1")
        ctl "ap fsc-wpa3 deauth-unprot 7"
        sleep 5
        st=$(wstate); n=$(gwping 5)
        if [ "$st" = COMPLETED ] && [ "$(wbssid)" = "$b1" ] && [ "$(dmesg | grep -c "deauthenticated from $b1")" = "$nd" ] &&
           grep -q "Reply to pending SA Query received from $b1" /tmp/wpa.log && [ "${n:-0}" -ge 3 ]; then
            t "unprot PASS SA Query answered, kept the association, ping $n/5"
        else t "unprot FAIL state=$st ping ${n:-0}/5"; fi
        grep -iE "SA Query|sa_query|deauth" /tmp/wpa.log | tail -4 | sed 's/^/[unprot-log] /'
    else t "unprot FAIL initial association"; fi
}; ;; esac

# ---- (e) ps: power save on (MAC_PM / beacon filter / TIM), traffic still flows
case " $TESTS " in *" ps "*) [ -n "$IF" ] && {
    if assoc ps fsc-wpa2 WPA-PSK fsc-passphrase && dhcp ps; then
        iw dev "$IF" set power_save on 2>&1 | sed 's/^/[ps] /'
        sleep 3
        p=$(iw dev "$IF" get power_save 2>&1)
        n=$(gwping 10)
        if echo "$p" | grep -q ": on" && [ "${n:-0}" -ge 8 ]; then t "ps PASS ($p) ping $n/10"
        else t "ps FAIL ($p) ping ${n:-0}/10"; fi
        iw dev "$IF" set power_save off 2>&1 | sed 's/^/[ps] /'
    else t "ps FAIL initial association"; fi
}; ;; esac

# The peer delays downlink beyond the MAC idle timer; the host also checks
# the AP's queue and the actual PM bit transitions, not just iw's setting.
idle_echo() {
    # Let link-local address setup settle. A control TX just as the peer
    # answers would wake the radio and drain its AP queue before the TIM.
    sleep 2
    reply=$({ printf 'D!CSF'; sleep 3; } | timeout 6 nc 10.0.2.2 "$PORT")
    [ "$reply" = '!CSF' ]
}
power_cycle() {
    assoc power fsc-wpa2 WPA-PSK fsc-passphrase && dhcp power || return 1
    iw dev "$IF" set power_save on && idle_echo || return 1
    ctl "rfkill on"
    [ "$(cat /sys/class/rfkill/rfkill*/hard | head -1)" = 1 ] && [ "$(wstate)" != COMPLETED ] || return 1
    ctl "rfkill off"
    for i in $(seq 1 30); do
        [ "$(wstate)" = COMPLETED ] && break
        sleep 1
    done
    [ "$(cat /sys/class/rfkill/rfkill*/hard | head -1)" = 0 ] && [ "$(wstate)" = COMPLETED ] || return 1
    iw dev "$IF" get power_save | grep -q ': on' || return 1
    dhcp power && idle_echo && iw dev "$IF" set power_save off || return 1
    iw dev "$IF" get power_save | grep -q ': off' && [ "$(gwping 3)" = 3 ]
}
case " $TESTS " in *" power "*)
    if [ -n "$IF" ] && power_cycle; then t "power PASS PS, delayed downlink before and after RF_KILL, active ping 3/3"
    else t "power FAIL state=$(wstate)"; fi
;; esac

# ---- (e) rfkill: the platform kill line asserts (CSR_GP_CNTRL HW_RF_KILL_SW +
# RF_KILL interrupt), the radio goes hard-blocked and the link drops; deasserted,
# the supplicant reconnects
case " $TESTS " in *" rfkill "*) [ -n "$IF" ] && {
    if assoc rfkill fsc-wpa2 WPA-PSK fsc-passphrase; then
        ctl "rfkill on"
        t1=0; while [ $t1 -lt 20 ]; do [ "$(cat /sys/class/rfkill/rfkill*/hard 2>/dev/null | head -1)" = 1 ] && break; sleep 1; t1=$((t1 + 1)); done
        h1=$(cat /sys/class/rfkill/rfkill*/hard 2>/dev/null | head -1); st1=$(wstate)
        ctl "rfkill off"
        t2=0; while [ $t2 -lt 20 ]; do [ "$(cat /sys/class/rfkill/rfkill*/hard 2>/dev/null | head -1)" = 0 ] && break; sleep 1; t2=$((t2 + 1)); done
        h2=$(cat /sys/class/rfkill/rfkill*/hard 2>/dev/null | head -1)
        t3=0; while [ $t3 -lt 60 ]; do [ "$(wstate)" = COMPLETED ] && break; sleep 1; t3=$((t3 + 1)); done
        st2=$(wstate)
        if [ "$h1" = 1 ] && [ "$st1" != COMPLETED ] && [ "$h2" = 0 ] && [ "$st2" = COMPLETED ]; then
            t "rfkill PASS blocked in ${t1}s ($st1), released in ${t2}s, reconnected in ${t3}s"
        else t "rfkill FAIL hard=$h1 state=$st1 -> hard=$h2 state=$st2"; fi
        dmesg | grep -iE "rf.?kill|radio" | tail -6 | sed 's/^/[rfkill-log] /'
    else t "rfkill FAIL initial association"; fi
}; ;; esac

# ---- (e) reload: unload iwlmvm + iwlwifi (firmware stop, device reset), load again,
# firmware boots a second time from scratch, interface up and associates
case " $TESTS " in *" reload "*) [ -n "$IF" ] && {
    killall wpa_supplicant 2>/dev/null; sleep 1
    ip link set "$IF" down 2>/dev/null
    rmmod iwlmvm 2>&1 | sed 's/^/[reload] /'; rmmod iwlwifi 2>&1 | sed 's/^/[reload] /'
    sleep 1
    insmod /mods/iwlwifi.ko $MODPARAMS 2>&1 | sed 's/^/[reload] /'
    insmod /mods/iwlmvm.ko 2>&1 | sed 's/^/[reload] /'
    IF=""
    for i in $(seq 1 40); do
        for d in /sys/class/net/*; do [ -d "$d/phy80211" ] && IF=$(basename "$d"); done
        [ -n "$IF" ] && break; sleep 1
    done
    if [ -n "$IF" ] && ip link set "$IF" up && assoc reload fsc-wpa2 WPA-PSK fsc-passphrase && dhcp reload && [ "$(gwping 3)" -ge 2 ]; then
        t "reload PASS iface=$IF"
    else t "reload FAIL iface=$IF state=$(wstate)"; fi
}; ;; esac
