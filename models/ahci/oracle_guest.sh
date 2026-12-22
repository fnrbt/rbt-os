#!/bin/sh
# Guest side of the fakeahci AHCI 1.3.1 (class 0x010601) Linux oracle probe.
# Emits "[t] <name> OK|FAIL <detail>" lines parsed by oracle_verdict.py.
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
say() { echo "[t] $*"; }

find_ahci_pci() {
    for d in /sys/bus/pci/devices/*; do
        [ -r "$d/class" ] || continue
        cls=$(cat "$d/class" 2>/dev/null)
        case "$cls" in
            0x010601)
                echo "$d"
                return 0
                ;;
        esac
    done
    return 1
}

wait_for_sda() {
    i=0
    while [ "$i" -lt 20 ]; do
        [ -b /dev/sda ] && [ -r /sys/block/sda/size ] && return 0
        sleep 1
        i=$((i + 1))
    done
    return 1
}

make_pattern() {
    # Deterministic non-repeating pseudo-random pattern without needing python.
    # $1 = output path, $2 = byte count
    out="$1"
    bytes="$2"
    awk -v n="$bytes" 'BEGIN {
        s = 0x13572468
        for (i = 0; i < n; i++) {
            s = (s * 1103515245 + 12345) % 2147483648
            printf "%c", int(s / 65536) % 256
        }
    }' > "$out"
}

PCI_DEV=$(find_ahci_pci)
if [ -z "$PCI_DEV" ]; then
    say "pci FAIL class-0x010601-not-found"
    exit 0
fi
BDF=$(basename "$PCI_DEV")
VID=$(cat "$PCI_DEV/vendor" 2>/dev/null)
DID=$(cat "$PCI_DEV/device" 2>/dev/null)
CLS=$(cat "$PCI_DEV/class" 2>/dev/null)
BAR5=$(sed -n '6p' "$PCI_DEV/resource" 2>/dev/null)
say "pci OK dev=$BDF id=$VID:$DID class=$CLS bar5=$BAR5"

if has probe; then
    for m in libahci ahci; do
        [ -r "/mods/$m.ko" ] || continue
        grep -q "^$(echo "$m" | tr - _) " /proc/modules || insmod "/mods/$m.ko" || say "insmod-fail $m"
    done
    if wait_for_sda; then
        DRV=""
        [ -L "$PCI_DEV/driver" ] && DRV=$(basename "$(readlink "$PCI_DEV/driver")")
        SECTORS=$(cat /sys/block/sda/size 2>/dev/null)
        MODEL=$(cat /sys/block/sda/device/model 2>/dev/null | tr -s ' ')
        DEVS=""
        for b in /sys/block/sd*; do
            [ -d "$b" ] || continue
            DEVS="$DEVS $(basename "$b"):$(cat "$b/size" 2>/dev/null)"
        done
        if [ -n "$DRV" ] && [ "${SECTORS:-0}" -gt 0 ]; then
            say "probe OK driver=$DRV devs=${DEVS# } model='$MODEL'"
        else
            say "probe FAIL driver=${DRV:-none} sectors=${SECTORS:-0}"
        fi
    else
        DRV=""
        [ -L "$PCI_DEV/driver" ] && DRV=$(basename "$(readlink "$PCI_DEV/driver")")
        say "probe FAIL no-sda driver=${DRV:-none}"
    fi
fi

if has rw; then
    if [ ! -b /dev/sda ]; then
        say "rw FAIL no-sda"
    else
        # 1) Single-sector (512B) write/read/cmp at LBA 16
        make_pattern /tmp/w1.bin 512
        # 2) Multi-sector (64 KiB = 128 sectors) write/read/cmp at LBA 256 (tests multi-PRDT)
        make_pattern /tmp/w64k.bin 65536
        # 3) Larger (256 KiB = 512 sectors) write/read/cmp at LBA 2048
        make_pattern /tmp/w256k.bin 262144

        RW_OK=1
        RW_MSG=""

        if ! dd if=/tmp/w1.bin of=/dev/sda bs=512 seek=16 count=1 conv=fsync 2>/dev/null; then
            RW_OK=0; RW_MSG="${RW_MSG} w1-write-fail"
        fi
        if ! dd if=/tmp/w64k.bin of=/dev/sda bs=4096 seek=32 count=16 conv=fsync 2>/dev/null; then
            RW_OK=0; RW_MSG="${RW_MSG} w64k-write-fail"
        fi
        if ! dd if=/tmp/w256k.bin of=/dev/sda bs=4096 seek=256 count=64 conv=fsync 2>/dev/null; then
            RW_OK=0; RW_MSG="${RW_MSG} w256k-write-fail"
        fi
        sync
        echo 3 > /proc/sys/vm/drop_caches 2>/dev/null || true

        if ! dd if=/dev/sda of=/tmp/r1.bin bs=512 skip=16 count=1 2>/dev/null; then
            RW_OK=0; RW_MSG="${RW_MSG} w1-read-fail"
        elif ! cmp -s /tmp/w1.bin /tmp/r1.bin; then
            RW_OK=0; RW_MSG="${RW_MSG} w1-cmp-fail"
        fi
        if ! dd if=/dev/sda of=/tmp/r64k.bin bs=4096 skip=32 count=16 2>/dev/null; then
            RW_OK=0; RW_MSG="${RW_MSG} w64k-read-fail"
        elif ! cmp -s /tmp/w64k.bin /tmp/r64k.bin; then
            RW_OK=0; RW_MSG="${RW_MSG} w64k-cmp-fail"
        fi
        if ! dd if=/dev/sda of=/tmp/r256k.bin bs=4096 skip=256 count=64 2>/dev/null; then
            RW_OK=0; RW_MSG="${RW_MSG} w256k-read-fail"
        elif ! cmp -s /tmp/w256k.bin /tmp/r256k.bin; then
            RW_OK=0; RW_MSG="${RW_MSG} w256k-cmp-fail"
        fi
        sync

        if [ "$RW_OK" = 1 ]; then
            say "rw OK 512B+64KiB+256KiB-verified"
        else
            say "rw FAIL${RW_MSG}"
        fi
    fi
fi

if has reload; then
    RELOAD_MODE=""
    if grep -q "^ahci " /proc/modules; then
        if rmmod ahci 2>/dev/null; then
            RELOAD_MODE="rmmod"
            sleep 1
            if insmod /mods/ahci.ko 2>/dev/null; then
                if wait_for_sda && [ -L "$PCI_DEV/driver" ]; then
                    DRV=$(basename "$(readlink "$PCI_DEV/driver")")
                    if [ -f /tmp/w64k.bin ]; then
                        echo 3 > /proc/sys/vm/drop_caches 2>/dev/null || true
                        if dd if=/dev/sda of=/tmp/r64k_post.bin bs=4096 skip=32 count=16 2>/dev/null && cmp -s /tmp/w64k.bin /tmp/r64k_post.bin; then
                            say "reload OK mode=$RELOAD_MODE driver=$DRV data=preserved"
                        else
                            say "reload FAIL mode=$RELOAD_MODE driver=$DRV data=mismatch"
                        fi
                    else
                        say "reload OK mode=$RELOAD_MODE driver=$DRV"
                    fi
                else
                    say "reload FAIL mode=$RELOAD_MODE not-rebound"
                fi
            else
                say "reload FAIL mode=$RELOAD_MODE insmod-failed"
            fi
        else
            say "reload FAIL rmmod-failed"
        fi
    elif [ -w /sys/bus/pci/drivers/ahci/unbind ] && [ -w /sys/bus/pci/drivers/ahci/bind ]; then
        RELOAD_MODE="sysfs"
        if echo "$BDF" > /sys/bus/pci/drivers/ahci/unbind 2>/dev/null; then
            sleep 1
            if echo "$BDF" > /sys/bus/pci/drivers/ahci/bind 2>/dev/null && wait_for_sda; then
                say "reload OK mode=$RELOAD_MODE driver=ahci"
            else
                say "reload FAIL mode=$RELOAD_MODE rebind-failed"
            fi
        else
            say "reload FAIL mode=$RELOAD_MODE unbind-failed"
        fi
    else
        say "reload FAIL no-reload-method"
    fi
fi
