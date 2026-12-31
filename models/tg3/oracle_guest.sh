#!/bin/sh
# Guest side of the faketg3 Broadcom BCM57766 (14e4:1686) Linux oracle probe.
# Emits "[t] <name> OK|FAIL <detail>" lines parsed by oracle_verdict.py.
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
say() { echo "[t] $*"; }

report_netdevs() {
    for n in /sys/class/net/*; do
        base=$(basename "$n")
        [ "$base" = "lo" ] && continue
        if [ -L "$n/device" ]; then
            say "$1 OK iface=$base mac=$(cat "$n/address" 2>/dev/null) carrier=$(cat "$n/carrier" 2>/dev/null)"
        fi
    done
}

find_tg3_pci() {
    for d in /sys/bus/pci/devices/*; do
        [ -r "$d/vendor" ] || continue
        v=$(cat "$d/vendor" 2>/dev/null)
        p=$(cat "$d/device" 2>/dev/null)
        if [ "$v" = "0x14e4" ] && [ "$p" = "0x1686" ]; then
            echo "$d"
            return 0
        fi
    done
    return 1
}

PCI_DEV=$(find_tg3_pci)
if [ -z "$PCI_DEV" ]; then
    say "pci FAIL 14e4:1686-not-found"
    exit 0
fi
CLS=$(cat "$PCI_DEV/class" 2>/dev/null)
RES=$(head -n 6 "$PCI_DEV/resource" 2>/dev/null | tr '\n' ';')
say "pci OK dev=$(basename "$PCI_DEV") class=$CLS bar=$RES"

if has probe; then
    for m in libphy broadcom tg3; do
        [ -r "/mods/$m.ko" ] || continue
        grep -q "^$(echo "$m" | tr - _) " /proc/modules || insmod "/mods/$m.ko" || say "insmod-fail $m"
    done
    sleep 2
    if [ -L "$PCI_DEV/driver" ]; then
        DRV=$(basename "$(readlink "$PCI_DEV/driver")")
        say "probe OK driver=$DRV"
    else
        say "probe FAIL driver-not-bound"
    fi
    report_netdevs netdev
fi

if has reload; then
    if rmmod tg3 2>/dev/null; then
        sleep 1
        if insmod /mods/tg3.ko 2>/dev/null; then
            sleep 2
            if [ -L "$PCI_DEV/driver" ]; then
                say "reload OK driver=$(basename "$(readlink "$PCI_DEV/driver")")"
                report_netdevs netdev-reload
            else
                say "reload FAIL driver-not-rebound"
            fi
        else
            say "reload FAIL insmod-failed"
        fi
    else
        say "reload FAIL rmmod-failed"
    fi
fi
