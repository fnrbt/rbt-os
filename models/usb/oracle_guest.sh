#!/bin/sh
# Guest side of the xHCI oracle (busybox sh).  Emits "[t] <name> OK|FAIL
# <detail>" lines for oracle_verdict.py; "@@HOST ctl <cmd>" asks the host
# (harness/hostctl.py) to pass a command to the model.
# Expects the default devices of run_oracle.sh: SuperSpeed disk on port 1,
# high-speed disk on port 5, full-speed audio/HID device on port 6.
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
say() { echo "[t] $*"; }
wait_for() {   # COND TRIES (0.2 s each)
    i=0
    while [ $i -lt "$2" ]; do
        eval "$1" && return 0
        sleep 0.2
        i=$((i + 1))
    done
    return 1
}
usbdev() {   # VID:PID SPEED -> sysfs dir
    for d in /sys/bus/usb/devices/*; do
        [ -f $d/idVendor ] && [ "$(cat $d/idVendor):$(cat $d/idProduct)" = $1 ] && [ "$(cat $d/speed)" = $2 ] && { echo $d; return 0; }
    done
    return 1
}
disk() {     # SPEED -> block device of the storage device at that speed
    u=$(usbdev 46f4:0001 $1) || return 1
    for b in /sys/block/sd*; do
        case $(readlink -f $b) in "$(readlink -f $u)"/*) echo /dev/$(basename $b); return 0;; esac
    done
    return 1
}
card() {     # ALSA card number of the dock audio device
    for c in /proc/asound/card[0-9]*; do
        [ "$(cat $c/usbid 2>/dev/null)" = 17ef:30d1 ] && { echo ${c#/proc/asound/card}; return 0; }
    done
    return 1
}
irqs() { awk '/xhci/ {for (i = 2; i <= NF && $i ~ /^[0-9]+$/; i++) n += $i} END {print n + 0}' /proc/interrupts; }
devices_up() { disk 5000 >/dev/null && disk 480 >/dev/null && card >/dev/null; }

PCI=
for d in /sys/bus/pci/devices/*; do
    [ "$(cat $d/class)" = 0x0c0330 ] && PCI=$d
done
[ -n "$PCI" ] || { say "pci FAIL no xHCI function"; exit 0; }
say "pci OK $(basename $PCI) id=$(cat $PCI/vendor):$(cat $PCI/device) rev=$(cat $PCI/revision) bar0=$(head -n1 $PCI/resource)"

if has probe; then
    drv=$(basename "$(readlink $PCI/driver)")
    [ "$drv" = xhci_hcd ] && say "probe OK driver=$drv" || say "probe FAIL driver=$drv"
fi

if has roothub; then
    got=
    for h in /sys/bus/usb/devices/usb*; do
        case $(readlink -f $h) in "$(readlink -f $PCI)"/*) got="$got $(cat $h/speed)/$(cat $h/maxchild)";; esac
    done
    [ "$got" = " 480/8 5000/4" ] && say "roothub OK speed/ports$got" || say "roothub FAIL speed/ports$got (want 480/8 5000/4)"
fi

if has enum; then
    if wait_for devices_up 100; then
        for x in "46f4:0001 5000" "46f4:0001 480" "17ef:30d1 12"; do
            d=$(usbdev $x) && say "enum OK $(basename $d) $x Mb/s $(cat $d/product) serial=$(cat $d/serial 2>/dev/null)" || say "enum FAIL $x"
        done
    else
        say "enum FAIL ss=$(disk 5000) hs=$(disk 480) card=$(card)"
        ls /sys/bus/usb/devices
    fi
fi

rw_one() {   # SPEED: 4 MiB in large requests, then one odd sector
    b=$(disk $1) || { say "rw FAIL no disk at $1"; return; }
    dd if=/dev/urandom of=/tmp/w bs=64k count=64 2>/dev/null
    echo "rbt-xhci-marker-$1" | dd of=/tmp/s bs=512 count=1 conv=sync 2>/dev/null
    dd if=/tmp/w of=$b bs=1M conv=fsync 2>/dev/null || { say "rw FAIL $1 write"; return; }
    dd if=/tmp/s of=$b bs=512 seek=20001 conv=fsync 2>/dev/null || { say "rw FAIL $1 write sector"; return; }
    echo 3 >/proc/sys/vm/drop_caches
    dd if=$b of=/tmp/r bs=1M count=4 2>/dev/null
    dd if=$b of=/tmp/t bs=512 skip=20001 count=1 2>/dev/null
    cmp /tmp/w /tmp/r && cmp /tmp/s /tmp/t && say "rw OK $1 Mb/s $b 4 MiB + sector verified" || say "rw FAIL $1 data mismatch"
    rm -f /tmp/w /tmp/r
}
if has rw; then rw_one 5000; rw_one 480; fi

if has irq; then
    n0=$(irqs)
    dd if=$(disk 480) of=/dev/null bs=64k count=16 iflag=direct 2>/dev/null
    n1=$(irqs)
    line=$(grep xhci /proc/interrupts | head -n1 | tr -s ' ')
    case $IRQ in msix) want=PCI-MSIX;; msi) want=PCI-MSI-;; intx) want=IO-APIC;; esac
    case "$line" in
        *$want*) [ "$n1" -gt "$n0" ] && say "irq OK $n0->$n1 $line" || say "irq FAIL count $n0->$n1 $line";;
        *) say "irq FAIL want $want: $line";;
    esac
fi

# usbmon's record of the iso OUT URBs: what Linux handed to xhci_hcd and got back
monsum() {
    awk '$4 ~ /^Zo:/ {n = $6; if (n > 5) n = 5; len = $(7 + n); split($5, st, ":")
         if ($3 == "S") {su++; sp += $6; sb += len} else {cu++; cp += $6; cb += len; if (st[1] != 0 || st[4] != 0) bad++}}
         END {printf "submitted %d urbs %d packets %d bytes, completed %d urbs %d packets %d bytes, %d not clean", su, sp, sb, cu, cp, cb, bad}' /tmp/mon
}
play() {   # FRAMES RATE BITS (the model checks every frame, oracle_verdict.py its log)
    cat /sys/kernel/debug/usb/usbmon/1u >/tmp/mon &
    mp=$!
    sleep 0.2
    play1 $*
    sleep 0.2
    kill $mp
    say "usbmon OK $(monsum)"
}
play1() {
    # Two periods of silence follow the pattern: snd-usb-audio may stop a drained
    # stream with its last URB prepared but not submitted (see README)
    if { uac2pat gen $1 $3; head -c $(($2 / 5 * $3 / 4)) /dev/zero; } | pcmio play /dev/snd/pcmC${C}D0p $2 $3 2 2>/tmp/err; then say "play OK $1 $2 $3"
    else say "play FAIL $1 $2 $3 $(cat /tmp/err)"; fi
}
if has audio; then
    if C=$(card) && wait_for '[ -c /dev/snd/pcmC${C}D0p ]' 20; then
        play 48000 48000 16
        play 48000 96000 24
        for r in 48000 44100; do
            if pcmio rec /dev/snd/pcmC${C}D0c $r 16 1 $r >/tmp/cap 2>/tmp/err; then
                o=$(uac2pat check /tmp/cap 1) && say "capture OK $r $o" || say "capture FAIL $r $o"
            else say "capture FAIL $r $(cat /tmp/err)"; fi
        done
    else say "play FAIL no card"; fi
fi

if has soak; then     # many short streams: every stop races the endpoint's last events
    C=$(card); n=0
    uac2pat gen 2400 16 >/tmp/short
    while [ $n -lt 60 ] && pcmio play /dev/snd/pcmC${C}D0p 48000 16 2 </tmp/short 2>/tmp/err; do n=$((n + 1)); done
    [ $n = 60 ] && say "soak OK $n streams" || say "soak FAIL after $n: $(cat /tmp/err)"
fi

if has hid; then
    ev=$(awk '/^N: /{n=$0} /^H: /{if (n ~ /Dock Gen2.*Consumer Control/) for (i = 2; i <= NF; i++) {sub("Handlers=", "", $i); if ($i ~ /^event/) print $i}}' /proc/bus/input/devices | head -n1)
    keys() { od -An -v -tx1 /tmp/ev 2>/dev/null | tr -s ' \n' ' ' | grep -o '01 00 73 00 0[01] 00 00 00' | cut -c14 | tr -d '\n'; }
    if [ -n "$ev" ]; then
        cat /dev/input/$ev >/tmp/ev &
        p=$!
        sleep 0.5
        echo "@@HOST ctl dev 6 button vol-up"
        wait_for '[ "$(keys)" = 10 ]' 300
        kill $p
        [ "$(keys)" = 10 ] && say "hid OK $ev KEY_VOLUMEUP press + release" || say "hid FAIL $ev '$(keys)'"
    else say "hid FAIL no Consumer Control input device"; fi
fi

if has hotplug; then
    for x in "1 5000" "5 480"; do
        set -- $x
        d=$(usbdev 46f4:0001 $2); n0=$(cat $d/devnum)
        dd if=$(disk $2) of=/tmp/h0 bs=512 skip=20001 count=1 2>/dev/null
        echo "@@HOST ctl dev $1 unplug"
        wait_for "! usbdev 46f4:0001 $2 >/dev/null" 600 || { say "hotplug FAIL port $1 still there"; continue; }
        echo "@@HOST ctl dev $1 plug"
        wait_for "disk $2 >/dev/null" 600 || { say "hotplug FAIL port $1 did not come back"; continue; }
        n1=$(cat $(usbdev 46f4:0001 $2)/devnum)
        dd if=$(disk $2) of=/tmp/h1 bs=512 skip=20001 count=1 2>/dev/null
        [ $n0 != $n1 ] && [ -s /tmp/h1 ] && cmp /tmp/h0 /tmp/h1 && say "hotplug OK port $1 devnum $n0->$n1, data read again" || say "hotplug FAIL port $1 devnum $n0->$n1"
    done
fi

if has reload; then
    a=$(basename $PCI)
    dd if=$(disk 480) of=/tmp/h0 bs=512 skip=20001 count=1 2>/dev/null
    echo $a >/sys/bus/pci/drivers/xhci_hcd/unbind
    if [ -e $PCI/driver ] || usbdev 46f4:0001 480 >/dev/null; then say "reload FAIL still bound"
    else
        echo $a >/sys/bus/pci/drivers/xhci_hcd/bind
        if wait_for devices_up 100; then
            dd if=$(disk 480) of=/tmp/h1 bs=512 skip=20001 count=1 2>/dev/null
            [ -s /tmp/h1 ] && cmp /tmp/h0 /tmp/h1 && say "reload OK rebound, all devices back, data kept" || say "reload FAIL data"
        else say "reload FAIL ss=$(disk 5000) hs=$(disk 480) card=$(card)"; fi
    fi
fi
say "done OK"
