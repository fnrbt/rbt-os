#!/bin/sh
# Guest side of the fakenvme NVMe 1.4 (1b36:0010) Linux oracle probe.
# Emits "[t] <name> OK|FAIL <detail>" lines parsed by oracle_verdict.py.
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
say() { echo "[t] $*"; }

find_nvme_pci() {
    for d in /sys/bus/pci/devices/*; do
        [ -r "$d/vendor" ] || continue
        v=$(cat "$d/vendor" 2>/dev/null)
        p=$(cat "$d/device" 2>/dev/null)
        c=$(cat "$d/class" 2>/dev/null)
        if [ "$v" = "0x1b36" ] && [ "$p" = "0x0010" ]; then
            echo "$d"
            return 0
        fi
        if [ "$c" = "0x010802" ]; then
            echo "$d"
            return 0
        fi
    done
    return 1
}

wait_for() {
    cond="$1"
    tries="$2"
    i=0
    while [ "$i" -lt "$tries" ]; do
        eval "$cond" && return 0
        sleep 0.2 2>/dev/null || sleep 1
        i=$((i + 1))
    done
    return 1
}

PCI_DEV=$(find_nvme_pci)
if [ -z "$PCI_DEV" ]; then
    say "pci FAIL 1b36:0010-not-found"
    exit 0
fi
VID=$(cat "$PCI_DEV/vendor" 2>/dev/null)
DID=$(cat "$PCI_DEV/device" 2>/dev/null)
CLS=$(cat "$PCI_DEV/class" 2>/dev/null)
RES=$(head -n 6 "$PCI_DEV/resource" 2>/dev/null | tr '\n' ';')
say "pci OK dev=$(basename "$PCI_DEV") id=$VID:$DID class=$CLS bar=$RES"

if has probe; then
    for m in hkdf nvme-keyring nvme-auth nvme-core nvme; do
        [ -r "/mods/$m.ko" ] || continue
        modname=$(echo "$m" | tr - _)
        grep -q "^$modname " /proc/modules || insmod "/mods/$m.ko" || say "insmod-fail $m"
    done
    wait_for '[ -L "$PCI_DEV/driver" ] && [ -b /dev/nvme0n1 ]' 30
    if [ -L "$PCI_DEV/driver" ] && [ -b /dev/nvme0n1 ]; then
        DRV=$(basename "$(readlink "$PCI_DEV/driver")")
        NSLIST=""
        for b in /dev/nvme0n*; do
            [ -b "$b" ] || continue
            bn=$(basename "$b")
            SZ=$(cat "/sys/block/$bn/size" 2>/dev/null || echo "?")
            NSID=$(cat "/sys/block/$bn/nsid" 2>/dev/null || echo "?")
            NSLIST="$NSLIST $bn(nsid=$NSID):${SZ}s"
            say "ns OK dev=$b nsid=$NSID sectors=$SZ"
        done
        IRQ_CNT=0
        if [ -d "$PCI_DEV/msi_irqs" ]; then
            IRQ_CNT=$(ls "$PCI_DEV/msi_irqs" 2>/dev/null | wc -l)
        fi
        say "probe OK driver=$DRV irq_vectors=$IRQ_CNT ns=${NSLIST# }"
    elif [ -L "$PCI_DEV/driver" ]; then
        DRV=$(basename "$(readlink "$PCI_DEV/driver")")
        say "probe FAIL driver=$DRV-but-no-nvme0n1"
    else
        say "probe FAIL driver-not-bound"
    fi
fi

if has rw; then
    if [ ! -b /dev/nvme0n1 ]; then
        say "rw FAIL no-nvme0n1"
    else
        RW_OK=1
        RW_INFO=""
        for b in /dev/nvme0n*; do
            [ -b "$b" ] || continue
            bn=$(basename "$b")
            # 1) 1 MiB write/read/cmp (exercises multi-page PRP lists in Linux nvme)
            dd if=/dev/urandom of="/tmp/w1_$bn.bin" bs=4096 count=256 status=none 2>/dev/null || \
                dd if=/dev/zero of="/tmp/w1_$bn.bin" bs=4096 count=256 status=none
            if ! dd if="/tmp/w1_$bn.bin" of="$b" bs=4096 count=256 conv=fsync status=none 2>/dev/null; then
                say "rw FAIL $bn-write-1m"
                RW_OK=0
                continue
            fi
            # 2) Single-sector 512B write at nonzero LBA (LBA 4096 = 2 MiB offset)
            printf "RBT-NVME-ORACLE-%s-LBA4096-" "$bn" > "/tmp/w2_$bn.bin"
            dd if=/dev/zero bs=1 count=$((512 - $(wc -c < "/tmp/w2_$bn.bin"))) >> "/tmp/w2_$bn.bin" 2>/dev/null
            if ! dd if="/tmp/w2_$bn.bin" of="$b" bs=512 count=1 seek=4096 conv=fsync status=none 2>/dev/null; then
                say "rw FAIL $bn-write-512"
                RW_OK=0
                continue
            fi
            sync
            echo 3 > /proc/sys/vm/drop_caches 2>/dev/null || true
            if ! dd if="$b" of="/tmp/r1_$bn.bin" bs=4096 count=256 status=none 2>/dev/null; then
                say "rw FAIL $bn-read-1m"
                RW_OK=0
                continue
            fi
            if ! cmp -s "/tmp/w1_$bn.bin" "/tmp/r1_$bn.bin"; then
                say "rw FAIL $bn-cmp-1m"
                RW_OK=0
                continue
            fi
            if ! dd if="$b" of="/tmp/r2_$bn.bin" bs=512 count=1 skip=4096 status=none 2>/dev/null; then
                say "rw FAIL $bn-read-512"
                RW_OK=0
                continue
            fi
            if ! cmp -s "/tmp/w2_$bn.bin" "/tmp/r2_$bn.bin"; then
                say "rw FAIL $bn-cmp-512"
                RW_OK=0
                continue
            fi
            RW_INFO="$RW_INFO $bn(1M+512B)"
            rm -f "/tmp/w1_$bn.bin" "/tmp/r1_$bn.bin" "/tmp/w2_$bn.bin" "/tmp/r2_$bn.bin"
        done
        if [ "$RW_OK" -eq 1 ]; then
            say "rw OK verified=${RW_INFO# }"
        fi
    fi
fi

if has reload; then
    # Remember markers keyed by NSID from nvme0n* if rw ran (note: reload can reorder /dev/nvme0nX minors)
    rm -f /tmp/pre_reload_*.bin
    HAVE_PRE=0
    for b in /dev/nvme0n*; do
        [ -b "$b" ] || continue
        bn=$(basename "$b")
        nsid=$(cat "/sys/block/$bn/nsid" 2>/dev/null || echo "$bn")
        if dd if="$b" of="/tmp/pre_reload_${nsid}.bin" bs=512 count=1 skip=4096 status=none 2>/dev/null; then
            HAVE_PRE=1
        fi
    done
    if rmmod nvme 2>/dev/null; then
        sleep 1
        if [ -L "$PCI_DEV/driver" ]; then
            say "reload FAIL driver-still-bound-after-rmmod"
        elif insmod /mods/nvme.ko 2>/dev/null; then
            wait_for '[ -L "$PCI_DEV/driver" ] && [ -b /dev/nvme0n1 ]' 30
            if [ -L "$PCI_DEV/driver" ] && [ -b /dev/nvme0n1 ]; then
                DRV=$(basename "$(readlink "$PCI_DEV/driver")")
                NS_CNT=$(ls /dev/nvme0n* 2>/dev/null | wc -l)
                if [ "$HAVE_PRE" -eq 1 ]; then
                    echo 3 > /proc/sys/vm/drop_caches 2>/dev/null || true
                    PERSIST_OK=1
                    MISMATCH=""
                    for b in /dev/nvme0n*; do
                        [ -b "$b" ] || continue
                        bn=$(basename "$b")
                        nsid=$(cat "/sys/block/$bn/nsid" 2>/dev/null || echo "$bn")
                        [ -r "/tmp/pre_reload_${nsid}.bin" ] || continue
                        if dd if="$b" of="/tmp/post_reload_${nsid}.bin" bs=512 count=1 skip=4096 status=none 2>/dev/null && \
                           cmp -s "/tmp/pre_reload_${nsid}.bin" "/tmp/post_reload_${nsid}.bin"; then
                            :
                        else
                            pre_s=$(head -c 40 "/tmp/pre_reload_${nsid}.bin" | tr -c '[:print:]' '.')
                            post_s=$(head -c 40 "/tmp/post_reload_${nsid}.bin" | tr -c '[:print:]' '.')
                            MISMATCH="$MISMATCH nsid=$nsid(dev=$bn):pre='$pre_s'!=post='$post_s'"
                            PERSIST_OK=0
                        fi
                    done
                    if [ "$PERSIST_OK" -eq 1 ]; then
                        say "reload OK driver=$DRV ns_count=$NS_CNT persist=yes"
                    else
                        say "reload FAIL data-mismatch-after-reload:${MISMATCH}"
                    fi
                else
                    say "reload OK driver=$DRV ns_count=$NS_CNT"
                fi
            else
                say "reload FAIL driver-or-ns-not-rebound"
            fi
        else
            say "reload FAIL insmod-failed"
        fi
    else
        say "reload FAIL rmmod-failed"
    fi
    rm -f /tmp/pre_reload_*.bin /tmp/post_reload_*.bin
fi
