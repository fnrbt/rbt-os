#!/bin/sh
# Guest side of the fakeamdgcn3 AMD Radeon R9 M395X (1002:6938, gfx802 Tonga) oracle probe.
# Emits "[t] <name> OK|FAIL <detail>" lines parsed by oracle_verdict.py.
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
say() { echo "[t] $*"; }

find_tonga_pci() {
    for d in /sys/bus/pci/devices/*; do
        [ -r "$d/vendor" ] || continue
        v=$(cat "$d/vendor" 2>/dev/null)
        p=$(cat "$d/device" 2>/dev/null)
        if [ "$v" = "0x1002" ]; then
            case "$p" in
                0x6920|0x6921|0x6929|0x692b|0x6938|0x6939|0x67df|0x67ef|0x67ff|0x67e0|0x67e3|0x67c4)
                    echo "$d"
                    return 0
                    ;;
            esac
        fi
    done
    return 1
}

PCI_DEV=$(find_tonga_pci)
if [ -z "$PCI_DEV" ]; then
    say "pci FAIL 1002:6938-not-found"
    exit 0
fi
VID=$(cat "$PCI_DEV/vendor" 2>/dev/null)
DID=$(cat "$PCI_DEV/device" 2>/dev/null)
CLS=$(cat "$PCI_DEV/class" 2>/dev/null)
SVID=$(cat "$PCI_DEV/subsystem_vendor" 2>/dev/null)
SSID=$(cat "$PCI_DEV/subsystem_device" 2>/dev/null)
say "pci OK dev=$(basename "$PCI_DEV") id=$VID:$DID subsys=$SVID:$SSID class=$CLS"

if has bars; then
    RES=$(head -n 6 "$PCI_DEV/resource" 2>/dev/null | tr '\n' ';')
    if [ -r "$PCI_DEV/resource0" ] && [ -r "$PCI_DEV/resource2" ] && [ -r "$PCI_DEV/resource5" ]; then
        say "bars OK $RES"
    else
        say "bars FAIL missing-bar0-bar2-bar5 $RES"
    fi
fi

if has mmio; then
    echo 1 >"$PCI_DEV/enable" 2>/dev/null || true
    if [ -r "$PCI_DEV/resource5" ]; then
        say "mmio OK resource5-accessible"
    else
        say "mmio FAIL resource5-unreadable"
    fi
fi
