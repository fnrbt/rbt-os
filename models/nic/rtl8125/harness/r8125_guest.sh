#!/bin/sh
# r8169 (RTL8125B) acceptance steps inside a busybox guest; shared by
# run_r8125.sh and the multi-device hook.  Env: TESTS, IFACE (default: the
# netdev of DEV_PCI, else eth0), PORT (host bulk peer via $GW), SOAK_S,
# BULK_MB, R8169_KO (reload), HOSTCTL=1 when the host watches the serial log
# for "[r8125-host] <cmd>" requests (cable flaps via QMP set_link).
# NET: the user-net /24 prefix (default 10.0.2; a second NIC in the same
# guest gets its own, e.g. 10.0.3).
# Prints "[r8125] ..." / "[<tag>] ..." lines; never powers off.
TESTS="${TESTS:-link ethtool net bulk stats}"
SOAK_S="${SOAK_S:-60}"; BULK_MB="${BULK_MB:-4}"
NET="${NET:-10.0.2}"; GW="$NET.2"
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
say() { echo "[r8125] $*"; }
find_if() {
    if [ -n "$DEV_PCI" ]; then
        for n in /sys/class/net/*; do
            case "$(readlink -f $n/device)" in */$DEV_PCI) basename $n; return;; esac
        done
    fi
    for n in /sys/class/net/*; do
        [ "$(basename "$(readlink -f $n/device/driver 2>/dev/null)")" = r8169 ] && { basename $n; return; }
    done
    echo eth0
}
carrier() { cat /sys/class/net/$IF/carrier 2>/dev/null; }
up_wait() {  # $1 = tenths of a second
    i=0; while [ $i -lt $1 ]; do
        [ "$(carrier)" = 1 ] && { say "carrier up after ${i}00ms"; return 0; }
        sleep 0.1; i=$((i+1)); done
    say "${2:-carrier timeout}"; return 1; }
down_wait() {
    i=0; while [ $i -lt $1 ]; do
        [ "$(carrier)" != 1 ] && { say "carrier down after ${i}00ms"; return 0; }
        sleep 0.1; i=$((i+1)); done
    say "carrier-down timeout"; return 1; }
pstate() { cat $D/power_state 2>/dev/null || echo "?"; }
rstatus() { cat $D/power/runtime_status 2>/dev/null; }
host() { echo "[r8125-host] $*"; sleep 1; }
ipcfg() {
    ip addr flush dev $IF 2>/dev/null
    if has dhcp; then
        udhcpc -i $IF -n -q -t 5 -T 2 -s /bin/udhcpc.script 2>&1 | sed 's/^/[dhcp] /'
    else
        ip addr add $NET.15/24 dev $IF 2>/dev/null; ip route add default via $GW dev $IF 2>/dev/null
    fi
}
pingt() { ping -c ${2:-3} -W 3 $GW | sed "s/^/[$1] /"; }
# After a resume r8169 reloads the PHY patch and resets the PHY: the wire is
# down for an autoneg while the carrier still reads up (the LinkChg of the
# drop is acked by rtl_hw_start, as on the real chip).  Wait for traffic.
traffic_wait() {  # $1 = tag, $2 = max seconds
    t=0; while [ $t -lt ${2:-20} ] && ! ping -c 1 -W 1 $GW >/dev/null 2>&1; do t=$((t+1)); done
    say "$1 traffic after ${t}s"
}
bulk() {  # $1 = bytes, $2 = tag
    dd if=/dev/urandom of=/tmp/r8_out bs=65536 count=$(($1/65536)) 2>/dev/null
    T0=$(cut -d' ' -f1 /proc/uptime)
    { printf '%016x' $1; cat /tmp/r8_out; } | nc $GW $PORT >/tmp/r8_in
    T1=$(cut -d' ' -f1 /proc/uptime)
    say "$2 out_sha $(sha256sum /tmp/r8_out | cut -d' ' -f1) in_sha $(sha256sum /tmp/r8_in | cut -d' ' -f1) bytes $1 got $(wc -c </tmp/r8_in) guest_s $T0-$T1"
    rm -f /tmp/r8_in /tmp/r8_out
}
IF="${IFACE:-$(find_if)}"
D=$(readlink -f /sys/class/net/$IF/device)
say "iface $IF pci $(basename "$D") driver=$(basename "$(readlink $D/driver)") cpus=$(grep -c ^processor /proc/cpuinfo) d=$(pstate)"
say "pci-id $(cat "$D/vendor"):$(cat "$D/device") revision=$(cat "$D/revision")"
grep -E "$IF|r8169" /proc/interrupts | sed 's/^/[irq] /'
ip link set lo up
ip link set $IF up
up_wait 150
say "link operstate=$(cat /sys/class/net/$IF/operstate) speed=$(cat /sys/class/net/$IF/speed) duplex=$(cat /sys/class/net/$IF/duplex)"
if has ethtool; then
    ethtool $IF | sed 's/^/[ethtool] /'
    ethtool -i $IF | sed 's/^/[ethtool-i] /'
    ethtool -k $IF | sed 's/^/[ethtool-k] /'
    ethtool -a $IF | sed 's/^/[ethtool-a] /'
    ethtool --show-eee $IF 2>&1 | sed 's/^/[ethtool-eee] /'
    ethtool -g $IF | sed 's/^/[ethtool-g] /'
    ethtool -c $IF 2>&1 | sed 's/^/[ethtool-c] /'
    ethtool -d $IF 2>&1 | head -40 | sed 's/^/[ethtool-d] /'
    cat /sys/class/hwmon/hwmon*/name /sys/class/hwmon/hwmon*/temp1_input 2>/dev/null | sed 's/^/[hwmon] /'
    ls /sys/class/leds 2>/dev/null | sed 's/^/[leds] /'
fi
if has net; then
    ipcfg
    ip addr show $IF | sed 's/^/[addr] /'
    pingt ping 5
    ping -c 3 -s 1400 -W 3 $GW | sed 's/^/[ping-big] /'
fi
has bulk && [ -n "$PORT" ] && bulk $((BULK_MB*1048576)) bulk
has stats && ethtool -S $IF | sed 's/^/[stats1] /'
if has offload; then
    # the same bulk with every offload off: the software paths must agree
    ethtool -K $IF tx off rx off tso off sg off 2>&1 | sed 's/^/[offload] /'
    [ -n "$PORT" ] && bulk 1048576 bulk-nooffload
    ethtool -K $IF tx on rx on tso on sg on 2>&1 | sed 's/^/[offload] /'
    ip link add link $IF name $IF.5 type vlan id 5 2>/dev/null && ip link set $IF.5 up && say "vlan5 up"
    ip link set $IF promisc on; ip link set $IF promisc off
    ip maddr add 01:00:5e:00:00:fb dev $IF 2>/dev/null
    ip link del $IF.5 2>/dev/null
    pingt ping-offload 2
fi
if has role; then
    # Master/slave timing applies only at 1000BASE-T and above. Observe the
    # resolved role after each renegotiation, not just the requested setting.
    for role in forced-master forced-slave preferred-master preferred-slave; do
        if ethtool -s $IF master-slave "$role" && down_wait 20 && up_wait 100; then
            ethtool $IF | sed -n "s/^[[:space:]]*\\(master-slave .*\\|Speed: .*\\|Link detected: .*\\)$/[role-$role] \\1/p"
        fi
    done
fi
if has forced; then
    # Compare the Linux PHY driver's link report with the MAC's
    # RTL8125 PHYstatus word (0x6c), including the negotiated pause bits.
    forced_status() {
        ethtool $IF | sed -n "s/^[[:space:]]*\\(Speed: .*\\|Duplex: .*\\|Auto-negotiation: .*\\|Link detected: .*\\)$/[forced-$1] \\1/p"
    }
    rate=100
    [ "$(cat /sys/class/net/$IF/speed)" = 10 ] && rate=10
    for duplex in half full; do
        if ethtool -s $IF speed "$rate" duplex "$duplex" autoneg off && down_wait 20 && up_wait 100; then
            forced_status "$duplex"
            ethtool -d $IF raw on | od -An -tx2 -j 108 -N 2 | sed "s/^[[:space:]]*/[forced-$duplex] PHYstatus: /"
        fi
    done
    if ethtool -s $IF autoneg on && down_wait 20 && up_wait 100; then
        forced_status restored
    fi
fi
if has flap; then
    # PHY-side: restart autonegotiation; MAC-side: cable pulls (host QMP set_link)
    ethtool -r $IF && say "autoneg restart"
    up_wait 100 && pingt ping-anrestart 2
    if [ "$HOSTCTL" = 1 ]; then
        k=1; while [ $k -le 3 ]; do
            host "link off"; down_wait 50
            host "link on"; up_wait 100 && say "flap $k up"
            k=$((k+1)); done
        pingt ping-flap 3
    fi
    # A 10/100 partner has no common mode while only 1000/Full is advertised.
    if ethtool -s $IF speed 1000 duplex full autoneg on && down_wait 20; then
        if up_wait 100 "1000-only advertisement did not link"; then
            say "forced-adv speed=$(cat /sys/class/net/$IF/speed)"
        elif [ "$(carrier)" = 0 ]; then
            say "forced-adv no carrier"
        fi
    fi
    # Restore every supported copper mode, without requesting 2.5G on 8168H.
    modes=0x80000000002f
    [ "$(cat "$D/device")" = 0x8168 ] && modes=0x2f
    if ethtool -s $IF advertise "$modes" && down_wait 20 && up_wait 100; then
        say "readv speed=$(cat /sys/class/net/$IF/speed)"
    fi
    pingt ping-readv 2
fi
if has rpm && [ "$HOSTCTL" = 1 ]; then
    # runtime PM: no link for 10 s -> D3hot with WAKE_PHY; cable back -> PME -> D0
    echo auto > $D/power/control
    host "link off"; down_wait 50
    i=0; while [ $i -lt 30 ] && [ "$(rstatus)" != suspended ]; do sleep 1; i=$((i+1)); done
    say "rpm idle ${i}s status=$(rstatus) d=$(pstate)"
    host "link on"
    i=0; while [ $i -lt 100 ] && [ "$(rstatus)" != active ]; do sleep 0.1; i=$((i+1)); done
    say "rpm wake ${i}00ms status=$(rstatus) d=$(pstate)"
    up_wait 100 && pingt ping-rpm 3
fi
if has suspend; then
    # s2idle with WoL (PHY) armed: the host pulls and restores the cable while
    # we sleep, so the chip must go D3hot and raise PME (checked in the model
    # log).  QEMU has no PME# -> GPE route on these machines, so the system
    # wake itself comes from the keyboard (QMP send-key, i8042 wakeup source).
    # Without the host helper, an RTC alarm (busybox has no rtcwake).
    if [ "$HOSTCTL" = 1 ]; then
        ethtool -s $IF wol p 2>&1 | sed 's/^/[ethtool-wol] /'
        say "wol=$(ethtool $IF | sed -n 's/^[[:space:]]*Wake-on: //p' | tail -n 1) wakeup=$(cat $D/power/wakeup)"
        K=/sys/devices/platform/i8042/serio0/power/wakeup
        [ -e $K ] && echo enabled > $K
        say "suspend s2idle wake=wol+key"
        host "pulse 6"
        host "key 9"
    else
        say "suspend s2idle wake=rtc"
        A=/sys/class/rtc/rtc0/wakealarm
        echo 0 > $A 2>/dev/null; echo +5 > $A
    fi
    grep -qw freeze /sys/power/state || say "FAIL s2idle: 'freeze' not in /sys/power/state ($(cat /sys/power/state))"
    if ! echo freeze > /sys/power/state; then say "FAIL s2idle: write to /sys/power/state failed"; fi
    say "resumed d=$(pstate)"
    ip link show $IF | sed 's/^/[resume-link] /'
    [ "$HOSTCTL" = 1 ] && ethtool -s $IF wol d 2>&1 | sed 's/^/[ethtool-wol] /'
    up_wait 100 && traffic_wait resume 20 && { pingt ping-resume 3; [ -n "$PORT" ] && has bulk && bulk 1048576 bulk-resume; }
fi
if has soak; then
    say "soak ${SOAK_S}s"
    ping -i 0.2 -q -w $SOAK_S $GW | sed 's/^/[soak] /' &
    j=0; while [ $j -lt $((SOAK_S/20)) ]; do bulk 1048576 soak-bulk; sleep 10; j=$((j+1)); done
    wait
fi
if has stats; then
    ethtool -S $IF | sed 's/^/[stats2] /'
    ip -s link show $IF | sed 's/^/[ipstats] /'
fi
if has reload; then
    ip link set $IF down
    rmmod r8169 && say "rmmod ok"
    insmod ${R8169_KO:-/mods/r8169.ko} && say "insmod ok"
    sleep 1
    IF=$(find_if); D=$(readlink -f /sys/class/net/$IF/device)
    ip link set $IF up
    up_wait 150 && say "reload link up"
    has net && { ipcfg; pingt ping-reload 3; }
fi
grep -E "$IF|r8169" /proc/interrupts | sed 's/^/[irq] /'
say "guest-done"
