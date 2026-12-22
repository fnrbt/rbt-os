#!/bin/sh
# Guest side of the FakeStorage PCIe SDHCI 3.0 Linux oracle probe.
# Emits "[t] <name> OK|FAIL <detail>" lines parsed by oracle_verdict.py.
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
say() { echo "[t] $*"; }

find_sdhci_pci() {
    for d in /sys/bus/pci/devices/*; do
        [ -r "$d/class" ] || continue
        c=$(cat "$d/class" 2>/dev/null)
        case "$c" in
            0x0805*) echo "$d"; return 0;;
        esac
    done
    return 1
}

wait_for_blk() {
    i=0
    while [ "$i" -lt 50 ]; do
        if [ -b /dev/mmcblk0 ] && [ -r /sys/block/mmcblk0/size ]; then
            sz=$(cat /sys/block/mmcblk0/size 2>/dev/null)
            if [ -n "$sz" ] && [ "$sz" -gt 0 ] 2>/dev/null; then
                return 0
            fi
        fi
        usleep 100000 2>/dev/null || sleep 1
        i=$((i + 1))
    done
    return 1
}

PCI_DEV=$(find_sdhci_pci)
if [ -z "$PCI_DEV" ]; then
    say "pci FAIL sdhci-0805-not-found"
    exit 0
fi
VND=$(cat "$PCI_DEV/vendor" 2>/dev/null)
DEV=$(cat "$PCI_DEV/device" 2>/dev/null)
CLS=$(cat "$PCI_DEV/class" 2>/dev/null)
RES=$(head -n 6 "$PCI_DEV/resource" 2>/dev/null | tr '\n' ';')
say "pci OK dev=$(basename "$PCI_DEV") id=${VND}:${DEV} class=$CLS bar=$RES"

if has probe; then
    for m in rpmb-core mmc_block sdhci cqhci sdhci-uhs2 sdhci-pci; do
        [ -r "/mods/$m.ko" ] || continue
        modname=$(echo "$m" | tr - _)
        grep -q "^${modname} " /proc/modules || insmod "/mods/$m.ko" || say "insmod-fail $m"
    done
    if wait_for_blk; then
        DRV=""
        [ -L "$PCI_DEV/driver" ] && DRV=$(basename "$(readlink "$PCI_DEV/driver")")
        SZ=$(cat /sys/block/mmcblk0/size 2>/dev/null)
        TYPE=""
        NAME=""
        for cd in /sys/bus/mmc/devices/*; do
            [ -d "$cd" ] || continue
            TYPE=$(cat "$cd/type" 2>/dev/null)
            NAME=$(cat "$cd/name" 2>/dev/null)
            break
        done
        if [ -n "$DRV" ]; then
            say "probe OK driver=$DRV dev=/dev/mmcblk0 sectors=$SZ type=$TYPE name=$NAME"
        else
            say "probe FAIL driver-not-bound sectors=$SZ"
        fi
    else
        DRV="none"
        [ -L "$PCI_DEV/driver" ] && DRV=$(basename "$(readlink "$PCI_DEV/driver")")
        say "probe FAIL mmcblk0-not-found driver=$DRV"
        ls -la /sys/bus/mmc/devices/ /sys/block/ /dev/mmc* 2>&1 || true
    fi
fi

if has rw; then
    if [ ! -b /dev/mmcblk0 ]; then
        say "rw FAIL mmcblk0-missing"
    else
        rw_ok=1
        detail=""
        # Deterministic non-zero payloads sourced from /bin/busybox
        dd if=/bin/busybox of=/tmp/w1.bin bs=512 count=1 2>/dev/null
        dd if=/bin/busybox of=/tmp/w128.bin bs=512 count=128 skip=16 2>/dev/null
        dd if=/bin/busybox of=/tmp/w256.bin bs=512 count=256 skip=64 2>/dev/null

        # 1) Single-block write/read/cmp at LBA 0
        if dd if=/tmp/w1.bin of=/dev/mmcblk0 bs=512 count=1 seek=0 conv=fsync 2>/dev/null; then
            sync
            echo 3 > /proc/sys/vm/drop_caches 2>/dev/null || true
            if dd if=/dev/mmcblk0 of=/tmp/r1.bin bs=512 count=1 skip=0 2>/dev/null && cmp -s /tmp/w1.bin /tmp/r1.bin; then
                detail="$detail s1=ok"
            else
                detail="$detail s1=cmp-fail"; rw_ok=0
            fi
        else
            detail="$detail s1=write-fail"; rw_ok=0
        fi

        # 2) Multi-block 64 KiB write/read/cmp at LBA 128
        if dd if=/tmp/w128.bin of=/dev/mmcblk0 bs=512 count=128 seek=128 conv=fsync 2>/dev/null; then
            sync
            echo 3 > /proc/sys/vm/drop_caches 2>/dev/null || true
            if dd if=/dev/mmcblk0 of=/tmp/r128.bin bs=512 count=128 skip=128 2>/dev/null && cmp -s /tmp/w128.bin /tmp/r128.bin; then
                detail="$detail m128=ok"
            else
                detail="$detail m128=cmp-fail"; rw_ok=0
            fi
        else
            detail="$detail m128=write-fail"; rw_ok=0
        fi

        # 3) Multi-block 128 KiB write/read/cmp at LBA 512
        if dd if=/tmp/w256.bin of=/dev/mmcblk0 bs=512 count=256 seek=512 conv=fsync 2>/dev/null; then
            sync
            echo 3 > /proc/sys/vm/drop_caches 2>/dev/null || true
            if dd if=/dev/mmcblk0 of=/tmp/r256.bin bs=512 count=256 skip=512 2>/dev/null && cmp -s /tmp/w256.bin /tmp/r256.bin; then
                detail="$detail m256=ok"
            else
                detail="$detail m256=cmp-fail"; rw_ok=0
            fi
        else
            detail="$detail m256=write-fail"; rw_ok=0
        fi

        # 4) Re-verify LBA 0 and LBA 128 intact (no offset aliasing)
        dd if=/dev/mmcblk0 of=/tmp/r1b.bin bs=512 count=1 skip=0 2>/dev/null
        dd if=/dev/mmcblk0 of=/tmp/r128b.bin bs=512 count=128 skip=128 2>/dev/null
        if cmp -s /tmp/w1.bin /tmp/r1b.bin && cmp -s /tmp/w128.bin /tmp/r128b.bin; then
            detail="$detail persist=ok"
        else
            detail="$detail persist=fail"; rw_ok=0
        fi

        if [ "$rw_ok" -eq 1 ]; then
            say "rw OK$detail"
        else
            say "rw FAIL$detail"
        fi
    fi
fi

if has reload; then
    if rmmod sdhci_pci 2>/dev/null; then
        sleep 1
        if [ -L "$PCI_DEV/driver" ]; then
            say "reload FAIL driver-still-bound-after-rmmod"
        elif insmod /mods/sdhci-pci.ko 2>/dev/null; then
            if wait_for_blk && [ -L "$PCI_DEV/driver" ]; then
                DRV=$(basename "$(readlink "$PCI_DEV/driver")")
                SZ=$(cat /sys/block/mmcblk0/size 2>/dev/null)
                if [ -r /tmp/w128.bin ]; then
                    echo 3 > /proc/sys/vm/drop_caches 2>/dev/null || true
                    if dd if=/dev/mmcblk0 of=/tmp/r128_reload.bin bs=512 count=128 skip=128 2>/dev/null && cmp -s /tmp/w128.bin /tmp/r128_reload.bin; then
                        say "reload OK driver=$DRV sectors=$SZ persist=ok"
                    else
                        say "reload FAIL driver=$DRV sectors=$SZ persist=cmp-fail"
                    fi
                else
                    say "reload OK driver=$DRV sectors=$SZ"
                fi
            else
                say "reload FAIL driver-or-mmcblk0-not-rebound"
            fi
        else
            say "reload FAIL insmod-failed"
        fi
    else
        say "reload FAIL rmmod-failed"
    fi
fi
