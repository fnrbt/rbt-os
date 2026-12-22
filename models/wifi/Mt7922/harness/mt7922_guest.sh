#!/bin/sh
# Guest side of the MT7922 acceptance run (busybox sh).  Prints "[t] <test> ..."
# result lines that mt7922_verdict.py parses.  TESTS = space list.
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
say() { echo "[t] $*"; }
# model control through the host bridge (mt7922_ctl.py follows the serial log)
ctl() { echo "[ctl] $*"; sleep 3; }

load_stack() {
    for m in ccm cmac libarc4 cfg80211 mac80211 mt76 mt76-connac-lib mt792x-lib mt7921-common; do
        [ -r /mods/$m.ko ] || continue
        grep -q "^$(echo $m | tr - _) " /proc/modules || insmod /mods/$m.ko || say "insmod-fail $m"
    done
    insmod /mods/mt7921e.ko || say "insmod-fail mt7921e"
}

wait_iface() {
    i=0
    while [ $i -lt 60 ]; do
        for n in /sys/class/net/*; do
            [ -d "$n/wireless" ] || [ -d "$n/phy80211" ] && { basename "$n"; return 0; }
        done
        sleep 1; i=$((i + 1))
    done
    return 1
}

load_stack
IF=$(wait_iface)
if [ -z "$IF" ]; then say "probe FAIL no-wireless-netdev"; exit 0; fi
say "probe OK iface=$IF mac=$(cat /sys/class/net/$IF/address) driver=$(basename $(readlink /sys/class/net/$IF/device/driver))"
PHY=$(basename $(readlink /sys/class/net/$IF/phy80211))
iw phy $PHY info >/tmp/phyinfo 2>&1
bands=$(grep -c '^	Band' /tmp/phyinfo)
he=$(grep -c 'HE Iftypes' /tmp/phyinfo)
six=$(grep -c '5955 MHz\|5955.0 MHz' /tmp/phyinfo)
say "phy $PHY bands=$bands he=$he 6g=$six fw=$(cat /sys/kernel/debug/ieee80211/$PHY/hwflags 2>/dev/null | head -1)"
iw phy $PHY info | grep -i 'firmware\|Supported Ciphers' -A8 | head -12

if has up; then
    if ip link set $IF up; then
        sleep 2
        st=$(cat /sys/class/net/$IF/operstate)
        say "up OK operstate=$st"
    else
        say "up FAIL"
    fi
fi

if has scan; then
    n=0; ok=0
    while [ $n -lt 3 ]; do
        iw dev $IF scan >/tmp/scan 2>&1 && { ok=1; break; }
        n=$((n + 1)); sleep 2
    done
    if [ $ok = 1 ]; then
        say "scan OK bss=$(grep -c '^BSS ' /tmp/scan)"
        grep -E '^BSS |SSID:|freq:|signal:' /tmp/scan
    else
        say "scan FAIL $(head -1 /tmp/scan)"
    fi
fi

if has scan6g; then
    # a regulatory domain that allows 6 GHz (US: LPI), then a scan that must find the 6 GHz AP
    iw reg set US
    i=0
    while [ $i -lt 20 ] && ! iw reg get | grep -q 'country US'; do sleep 1; i=$((i + 1)); done
    sleep 2
    iw reg get | grep -E 'country|5925|6425|7125' | head -4
    n=0; found=0
    while [ $n -lt 3 ] && [ $found = 0 ]; do
        iw dev $IF scan >/tmp/scan6 2>&1
        rc=$?
        echo "[scan6g] state $(cat /sys/class/net/$IF/operstate) flags $(cat /sys/class/net/$IF/flags) rfkill $(cat /sys/class/rfkill/rfkill*/hard 2>/dev/null | tr '\n' ,)/$(cat /sys/class/rfkill/rfkill*/soft 2>/dev/null | tr '\n' ,)"
        echo "[scan6g] try $n rc=$rc lines=$(wc -l </tmp/scan6) $(grep -c '^BSS ' /tmp/scan6) bss; $(grep -v '^[[:space:]]' /tmp/scan6 | grep -v '^BSS' | head -2)"
        grep -q 'freq: 61[0-9][0-9]\|freq: 6[0-9][0-9][0-9]' /tmp/scan6 && found=1
        n=$((n + 1))
    done
    grep -E '^BSS |SSID:|freq:|signal:' /tmp/scan6
    if [ $found = 1 ]; then
        say "scan6g OK $(grep -B3 -A6 'freq: 6' /tmp/scan6 | grep -E 'SSID:|freq:' | tr -d '\t' | tr '\n' ' ')"
    else
        say "scan6g FAIL no-6GHz-BSS $(iw reg get | grep country | head -1)"
    fi
fi

# ---- 6 GHz preferred scanning channels. mt792x sets WIPHY_FLAG_SPLIT_SCAN_6GHZ, so cfg80211
# scans 6 GHz in a separate request; with this kernel that request holds only PSC channels
# (plus RNR-reported ones) whether or not the co-located flag is set; a non-PSC channel is only
# scanned when asked for by frequency. fsc-6g sits on PSC 37 (6135 MHz), fsc-6g-np on non-PSC
# 9 (5995 MHz). (The idle radio parks on 6 GHz ch 1, so the non-PSC AP must not be there.)
if has psc; then
    ip link set $IF up
    iw reg get | grep -q 'country US' || { iw reg set US; i=0; while [ $i -lt 20 ] && ! iw reg get | grep -q 'country US'; do sleep 1; i=$((i + 1)); done; sleep 2; }
    psc_scan() {  # $1 = out file, rest = scan arguments; retries while the scan is busy
        out=$1; shift
        n=0
        while [ $n -lt 3 ]; do
            iw dev $IF scan "$@" >$out 2>&1 && break
            sleep 2; n=$((n + 1))
        done
    }
    has_f() { grep -q "freq: $2\(\.0\)\?\$" $1; }
    psc_scan /tmp/scanc flush coloc
    psc_scan /tmp/scanp flush
    psc_scan /tmp/scanq flush freq 5995
    c37=0; c9=0; p37=0; p9=0; q9=0
    has_f /tmp/scanc 6135 && c37=1; has_f /tmp/scanc 5995 && c9=1
    has_f /tmp/scanp 6135 && p37=1; has_f /tmp/scanp 5995 && p9=1
    has_f /tmp/scanq 5995 && q9=1
    ctl status
    if [ $c37 = 1 ] && [ $c9 = 0 ] && [ $p37 = 1 ] && [ $p9 = 0 ] && [ $q9 = 1 ]; then
        say "psc OK coloc + plain scan: PSC 6135 found, non-PSC 5995 not scanned; freq 5995 scan: found"
    else
        say "psc FAIL coloc 6135=$c37 5995=$c9 (want 1/0), plain 6135=$p37 5995=$p9 (want 1/0), freq-5995 scan $q9 (want 1)"
        grep -E '^BSS |freq:|SSID:' /tmp/scanc /tmp/scanp /tmp/scanq | head -30
    fi
fi

# ---- association (wpa_supplicant) + DHCP + ping
cat >/bin/udhcpc.sh <<'EOS'
#!/bin/sh
case "$1" in
  bound|renew)
    ifconfig $interface $ip netmask ${subnet:-255.255.255.0}
    [ -n "$router" ] && { route del default 2>/dev/null; route add default gw ${router%% *} dev $interface; }
    echo "[dhcp] $1 $ip router $router" ;;
esac
EOS
chmod +x /bin/udhcpc.sh
wpa_state() { wpa_cli -i $IF status 2>/dev/null | sed -n 's/^wpa_state=//p'; }
wait_state() {  # $1 = state, $2 = seconds
    i=0
    while [ $i -lt $2 ]; do [ "$(wpa_state)" = "$1" ] && return 0; sleep 1; i=$((i + 1)); done
    return 1
}
start_supp() {  # $1 = network block body
    killall wpa_supplicant 2>/dev/null; sleep 1
    mkdir -p /var/run/wpa_supplicant; rm -f /tmp/wpa.log
    printf 'ctrl_interface=/var/run/wpa_supplicant\nupdate_config=0\n%s\n' "$1" >/tmp/wpa.conf
    wpa_supplicant -B -D nl80211 -i $IF -c /tmp/wpa.conf -f /tmp/wpa.log -dd
}
net_check() {  # $1 = test tag
    if udhcpc -i $IF -n -q -t 6 -T 3 -s /bin/udhcpc.sh >/tmp/dhcp.log 2>&1; then
        say "dhcp OK $(ip -4 addr show $IF | sed -n 's/.*inet \([0-9.\/]*\).*/\1/p') ($1)"
        gw=$(ip route | sed -n 's/^default via \([0-9.]*\).*/\1/p')
        if ping -c 5 -W 3 ${gw:-10.0.2.2} >/tmp/ping.log 2>&1; then
            say "ping OK $(grep -E 'packets transmitted|min/avg' /tmp/ping.log | tr '\n' ' ') ($1)"
        else
            say "ping FAIL $(tail -2 /tmp/ping.log | tr '\n' ' ') ($1)"
        fi
    else
        say "dhcp FAIL $(tail -2 /tmp/dhcp.log | tr '\n' ' ') ($1)"
        say "ping FAIL no-dhcp ($1)"
    fi
    iw dev $IF link | sed 's/^/  link: /'
    iw dev $IF station dump | grep -E 'signal|bitrate|tx retries|tx failed|rx packets|tx packets' | sed 's/^/  sta: /'
}

if has auth-recovery; then
    . /bin/auth_recovery.sh
    if auth_recovery "$IF" /bin/udhcpc.sh; then
        say "auth-recovery OK Linux WPA2 wrong-key recovery and WPA3 remote deauth recovery"
    else
        say "auth-recovery FAIL"
    fi
fi

if has connect; then
    ip link set $IF up
    start_supp 'network={
	ssid="fsc-open"
	key_mgmt=NONE
	scan_ssid=1
}'
    if wait_state COMPLETED 60; then
        say "connect OK $(wpa_cli -i $IF status | grep -E '^(bssid|freq|ssid)=' | tr '\n' ' ')"
        net_check open
    else
        say "connect FAIL state=$(wpa_state)"
        tail -30 /tmp/wpa.log
    fi
fi

secure_test() {  # $1 = tag, $2 = network block
    ip link set $IF up
    iw event -t -f >/tmp/iwev.log 2>&1 & evpid=$!
    start_supp "$2"
    if wait_state COMPLETED 90; then
        say "$1 OK $(wpa_cli -i $IF status | grep -E '^(bssid|freq|ssid|key_mgmt|pairwise_cipher|group_cipher|pmf)=' | tr '\n' ' ')"
        net_check $1
    else
        say "$1 FAIL state=$(wpa_state)"
        grep -E 'WPA:|set_key|TX status|tx_status|ack=|[Dd]eauth|reason|4/4|PTK|GTK|SAE:|CTRL-EVENT' /tmp/wpa.log | grep -vE 'EAP Session|REGDOM|clearing|alg=0 addr=\(nil\)' | tail -60 | sed 's/^/  wpa: /'
        tail -30 /tmp/iwev.log | sed 's/^/  iwev: /'
    fi
    kill $evpid 2>/dev/null
    killall wpa_supplicant 2>/dev/null; sleep 1
}
has wpa2 && secure_test wpa2 'network={
	ssid="fsc-wpa2"
	psk="fsc-passphrase"
	key_mgmt=WPA-PSK
	scan_ssid=1
}'
has wpa3 && secure_test wpa3 'sae_pwe=2
network={
	ssid="fsc-wpa3"
	sae_password="fsc-sae-password"
	key_mgmt=SAE
	ieee80211w=2
	scan_ssid=1
}'

bssid_now() { wpa_cli -i $IF status 2>/dev/null | sed -n 's/^bssid=//p'; }
ping_gw() {  # $1 = count; prints received count
    gw=$(ip route | sed -n 's/^default via \([0-9.]*\).*/\1/p')
    ping -c $1 -i 1 -W 3 ${gw:-10.0.2.2} 2>/dev/null | sed -n 's/.* \([0-9]*\) packets received.*/\1/p;s/.* \([0-9]*\) received.*/\1/p' | head -1
}

# (e) roam: two APs of fsc-roam; the strong one disappears -> firmware beacon loss -> reconnect to the other
if has roam; then
    ip link set $IF up
    start_supp 'network={
	ssid="fsc-roam"
	psk="fsc-passphrase"
	key_mgmt=WPA-PSK
	scan_ssid=1
}'
    if wait_state COMPLETED 90; then
        b1=$(bssid_now)
        udhcpc -i $IF -n -q -t 6 -T 3 -s /bin/udhcpc.sh >/dev/null 2>&1
        say "roam-ap-off $b1"
        ctl "ap $b1 off"
        t=0; while [ $t -lt 60 ]; do b2=$(bssid_now); [ "$(wpa_state)" = COMPLETED ] && [ -n "$b2" ] && [ "$b2" != "$b1" ] && break; sleep 1; t=$((t + 1)); done
        if [ "$(wpa_state)" = COMPLETED ] && [ "$b2" != "$b1" ]; then
            n=$(ping_gw 5)
            if [ "${n:-0}" -ge 3 ]; then say "roam OK $b1 -> $b2 after ${t}s, ping $n/5 $(wpa_cli -i $IF status | sed -n 's/^freq=/freq=/p')"
            else say "roam FAIL reconnected $b1 -> $b2 but ping $n/5"; fi
        else
            say "roam FAIL state=$(wpa_state) bssid=$(bssid_now) (was $b1)"
            grep -E 'CTRL-EVENT|beacon|Beacon' /tmp/wpa.log | tail -12
        fi
        ctl "ap $b1 on"
    else
        say "roam FAIL initial state=$(wpa_state)"
    fi
    dmesg | grep -iE 'beacon|connection loss|disassoc|deauth' | tail -6 | sed 's/^/  roam: /'
    killall wpa_supplicant 2>/dev/null; sleep 1
fi

# (e) power save: PS on, idle gaps so the firmware dozes, the AP buffers and wakes us via the TIM
if has ps; then
    ip link set $IF up
    start_supp 'network={
	ssid="fsc-open"
	key_mgmt=NONE
	scan_ssid=1
}'
    if wait_state COMPLETED 60 && udhcpc -i $IF -n -q -t 6 -T 3 -s /bin/udhcpc.sh >/dev/null 2>&1; then
        iw dev $IF set power_save on
        pss=$(iw dev $IF get power_save)
        sleep 2
        n=$(ping_gw 10)
        gw=$(ip route | sed -n 's/^default via \([0-9.]*\).*/\1/p')
        sleep 1; ping -c 3 -i 2 -W 3 ${gw:-10.0.2.2} >/tmp/ps2.log 2>&1; n2=$(sed -n 's/.* \([0-9]*\) packets received.*/\1/p;s/.* \([0-9]*\) received.*/\1/p' /tmp/ps2.log | head -1)
        # inbound while dozing, from a wired host behind the AP: a broadcast who-has for our
        # address (the AP holds it for the DTIM; the firmware ARP offload answers it) and
        # unicast echo requests (the AP buffers them and sets our TIM bit; we must wake)
        myip=$(ip -4 addr show $IF | sed -n 's/.*inet \([0-9.]*\).*/\1/p' | head -1)
        mymac=$(cat /sys/class/net/$IF/address)
        # The final foreground ping wakes the station. Allow its dynamic
        # idle timeout to expire before injecting the broadcast.
        sleep 1
        ctl "wired arp ${myip:-10.0.2.15}"
        # spaced in model time (the ctl bridge may deliver these in one burst): the ARP
        # first, alone in the AP's buffer, then the echo requests
        for d in 600 1200 1800; do ctl "wired ping $mymac ${myip:-10.0.2.15} $d"; done
        sleep 3
        ctl status
        iw dev $IF set power_save off
        if [ "${n:-0}" -ge 8 ] && [ "${n2:-0}" -ge 2 ]; then say "ps OK $pss ping $n/10 sparse $n2/3"
        else say "ps FAIL $pss ping ${n:-0}/10 sparse ${n2:-0}/3"; fi
    else
        say "ps FAIL connect state=$(wpa_state)"
    fi
    killall wpa_supplicant 2>/dev/null; sleep 1
fi

# (e) rfkill: the platform kill line blocks the radio (WF_RF_PIN poll), then releases it
if has rfkill; then
    ip link set $IF up
    start_supp 'network={
	ssid="fsc-open"
	key_mgmt=NONE
	scan_ssid=1
}'
    if wait_state COMPLETED 60; then
        ctl "rfkill off"
        t=0; while [ $t -lt 20 ]; do [ "$(cat /sys/class/rfkill/rfkill*/hard 2>/dev/null | head -1)" = 1 ] && break; sleep 1; t=$((t + 1)); done
        hard=$(cat /sys/class/rfkill/rfkill*/hard 2>/dev/null | head -1); st1=$(wpa_state); op1=$(cat /sys/class/net/$IF/operstate)
        ctl "rfkill on"
        t2=0; while [ $t2 -lt 20 ]; do [ "$(cat /sys/class/rfkill/rfkill*/hard 2>/dev/null | head -1)" = 0 ] && break; sleep 1; t2=$((t2 + 1)); done
        hard2=$(cat /sys/class/rfkill/rfkill*/hard 2>/dev/null | head -1)
        ip link set $IF up 2>/dev/null
        wait_state COMPLETED 60
        st2=$(wpa_state)
        if [ "$hard" = 1 ] && [ "$st1" != COMPLETED ] && [ "$hard2" = 0 ] && [ "$st2" = COMPLETED ]; then
            say "rfkill OK blocked after ${t}s ($st1, $op1), released after ${t2}s, reconnected"
        else
            say "rfkill FAIL hard=$hard state=$st1 oper=$op1 -> hard=$hard2 state=$st2"
        fi
    else
        say "rfkill FAIL connect state=$(wpa_state)"
    fi
    killall wpa_supplicant 2>/dev/null; sleep 1
fi

# WoWLAN across s2idle: armed for magic packet + disconnect, the host suspends with the link
# up; while it sleeps a wired host sends who-has (firmware ARP offload must answer), a unicast
# echo (no trigger: held back) and a magic packet (wake: PME#).  The PME# is relayed as a
# keyboard event by the ctl bridge (no PME -> GPE route in QEMU pc); an RTC alarm is the
# fallback.  After resume the association must still be the same one (no reconnect).
icmp_in_echos() { awk '/^Icmp:/ { if (!h) { for (i = 1; i <= NF; i++) if ($i == "InEchos") c = i; h = 1 } else print $c }' /proc/net/snmp; }
if has wowlan; then
    ip link set $IF up
    start_supp 'network={
	ssid="fsc-wpa2"
	psk="fsc-passphrase"
	key_mgmt=WPA-PSK
	scan_ssid=1
}'
    if wait_state COMPLETED 60 && udhcpc -i $IF -n -q -t 6 -T 3 -s /bin/udhcpc.sh >/dev/null 2>&1; then
        b0=$(bssid_now)
        PHY=$(basename $(readlink /sys/class/net/$IF/phy80211))
        D=$(readlink -f /sys/class/net/$IF/device)
        myip=$(ip -4 addr show $IF | sed -n 's/.*inet \([0-9.]*\).*/\1/p' | head -1)
        mymac=$(cat /sys/class/net/$IF/address)
        iw phy $PHY wowlan enable magic-packet disconnect
        echo "[wowlan] $(iw phy $PHY wowlan show | tr '\n' ' ')"
        wk=$(cat $D/power/wakeup 2>/dev/null)
        # bridge first (it handles commands in order), then the model; the model's immediate
        # echo request tells us both are in place
        e0=$(icmp_in_echos)
        ctl "pme-relay on"
        ctl "wired wow-arm $mymac ${myip:-10.0.2.15}"
        i=0; while [ $i -lt 60 ] && [ "$(icmp_in_echos)" -le "${e0:-0}" ]; do sleep 1; i=$((i + 1)); done
        armed=$([ "$(icmp_in_echos)" -gt "${e0:-0}" ] && echo yes || echo no)
        K=/sys/devices/platform/i8042/serio0/power/wakeup
        [ -e $K ] && echo enabled > $K
        A=/sys/class/rtc/rtc0/wakealarm
        echo 0 > $A 2>/dev/null; echo +120 > $A
        nl0=$(wc -l </tmp/wpa.log)
        echo "[wowlan] suspending (armed=$armed device wakeup=$wk)"
        if echo freeze > /sys/power/state; then rc=ok; else rc=fail; fi
        wirq=$(cat /sys/power/pm_wakeup_irq 2>/dev/null)
        echo 0 > $A 2>/dev/null
        echo "[wowlan] resumed rc=$rc wakeup_irq=${wirq:-?}"
        sleep 2
        b1=$(bssid_now); st=$(wpa_state)
        reassoc=$(tail -n +$((nl0 + 1)) /tmp/wpa.log | grep -c 'Trying to associate\|CTRL-EVENT-DISCONNECTED')
        n=$(ping_gw 3)
        iw phy $PHY wowlan disable
        ctl status
        if [ $rc = ok ] && [ "$armed" = yes ] && [ "$st" = COMPLETED ] && [ "$b1" = "$b0" ] && [ "$reassoc" = 0 ] && [ "${n:-0}" -ge 2 ] && [ "$wk" = enabled ]; then
            say "wowlan OK suspend/resume with link kept ($b0), wakeup_irq=${wirq:-?}, ping $n/3"
        else
            say "wowlan FAIL rc=$rc armed=$armed wakeup=$wk state=$st bssid $b0 -> $b1 reassoc=$reassoc ping ${n:-0}/3 wakeup_irq=${wirq:-?}"
        fi
    else
        say "wowlan FAIL connect state=$(wpa_state)"
    fi
    killall wpa_supplicant 2>/dev/null; sleep 1
fi

# AP-initiated deauthentication / disassociation (open, and WPA3 where the frame is a
# CCMP-protected robust management frame): the STA must accept it, report the AP's reason
# (not locally generated) and reconnect. $1 = deauth|disassoc
ap_kick_test() {
    kind=$1; reason=$2
    for t in open wpa3; do
        ip link set $IF up
        if [ $t = open ]; then
            start_supp 'network={
	ssid="fsc-open"
	key_mgmt=NONE
	scan_ssid=1
}'
        else
            start_supp 'sae_pwe=2
network={
	ssid="fsc-wpa3"
	sae_password="fsc-sae-password"
	key_mgmt=SAE
	ieee80211w=2
	scan_ssid=1
}'
        fi
        if ! wait_state COMPLETED 60; then say "ap$kind FAIL $t: no initial connection state=$(wpa_state)"; continue; fi
        b=$(bssid_now)
        ctl "ap $b $kind $reason"
        i=0
        while [ $i -lt 20 ] && ! grep -q "CTRL-EVENT-DISCONNECTED bssid=$b reason=$reason" /tmp/wpa.log; do sleep 1; i=$((i + 1)); done
        ev=$(grep -o "CTRL-EVENT-DISCONNECTED bssid=$b reason=[0-9]*[a-z_= 0-9]*" /tmp/wpa.log | head -1)
        if [ -z "$ev" ]; then say "ap$kind FAIL $t: no disconnect event"; continue; fi
        case "$ev" in *locally_generated=1*) say "ap$kind FAIL $t: disconnect was local ($ev)"; continue;; esac
        case "$ev" in *"reason=$reason"*) ;; *) say "ap$kind FAIL $t: wrong reason ($ev)"; continue;; esac
        if wait_state COMPLETED 60; then
            say "ap$kind OK $t: $ev, reconnected to $(bssid_now)"
        else
            say "ap$kind FAIL $t: no reconnect after $ev state=$(wpa_state)"
        fi
    done
    ctl status
    killall wpa_supplicant 2>/dev/null; sleep 1
}
has apdeauth && ap_kick_test deauth 2
has apdisassoc && ap_kick_test disassoc 8

if has reload; then
    killall wpa_supplicant 2>/dev/null
    ip link set $IF down 2>/dev/null
    rmmod mt7921e && say "rmmod OK" || say "rmmod FAIL"
    sleep 1
    insmod /mods/mt7921e.ko
    IF2=$(wait_iface)
    if [ -n "$IF2" ] && ip link set $IF2 up; then say "reload OK iface=$IF2"; else say "reload FAIL"; fi
    IF=$IF2
fi
say "done"
