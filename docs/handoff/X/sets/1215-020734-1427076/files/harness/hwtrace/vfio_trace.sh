#!/usr/bin/env bash
# Run ON the machine that has the real device: hand one PCI function to a
# throwaway KVM guest through vfio-pci with BAR mmap disabled (every MMIO access
# traps to QEMU and is traced), record config space, MMIO, interrupts and the
# guest's phase markers in one timestamped QEMU trace, then give the device back
# to its host driver exactly as it was.
#
#   sudo -v; vfio_trace.sh BDF KERNEL INITRD OUTDIR [MEM_MB]
#
# Runtime-only changes: driver_override + unbind/bind (and vfio-pci modules if
# they were not loaded).  The EXIT trap restores the original driver binding and
# unloads modules this script loaded, even on failure or timeout.
set -uo pipefail
BDF="$1"; KERNEL="$2"; INITRD="$3"; OUT="$4"; MEM="${5:-2048}"
[[ "$BDF" == *:*:*.* ]] || BDF="0000:$BDF"
TIMEOUT="${TIMEOUT:-300}"
QEMU="${QEMU:-qemu-system-x86_64}"
DEV=/sys/bus/pci/devices/$BDF
[[ -e $DEV ]] || { echo "no device $BDF" >&2; exit 2; }
mkdir -p "$OUT"
ORIG_DRV="$(basename "$(readlink -f "$DEV/driver" 2>/dev/null)" 2>/dev/null || true)"
ORIG_OVR="$(cat "$DEV/driver_override")"
MODS_BEFORE="$(lsmod | awk 'NR>1 {print $1}' | sort)"
LOADED=()   # filled after modprobe: every module that appeared (vfio*, iommufd, ...)
GRP="$(basename "$(readlink "$DEV/iommu_group")")"
others="$(ls "/sys/kernel/iommu_groups/$GRP/devices" | grep -v "^$BDF$" || true)"
[[ -z "$others" ]] || { echo "IOMMU group $GRP is shared with: $others (refusing)" >&2; exit 2; }
echo "device $BDF driver=$ORIG_DRV override='$ORIG_OVR' group=$GRP" | tee "$OUT/host.txt"

restore() {
    set +e
    pkill -f "hwtrace-$BDF" 2>/dev/null; sleep 1
    cur="$(basename "$(readlink -f "$DEV/driver" 2>/dev/null)" 2>/dev/null)"
    [[ -n "$cur" && "$cur" != "$ORIG_DRV" ]] && echo "$BDF" | sudo tee "$DEV/driver/unbind" >/dev/null
    if [[ -z "$ORIG_OVR" || "$ORIG_OVR" == "(null)" ]]; then echo | sudo tee "$DEV/driver_override" >/dev/null
    else echo "$ORIG_OVR" | sudo tee "$DEV/driver_override" >/dev/null; fi
    if [[ -n "$ORIG_DRV" ]]; then
        [[ -e "$DEV/driver" ]] || echo "$BDF" | sudo tee "/sys/bus/pci/drivers/$ORIG_DRV/bind" >/dev/null
    fi
    for m in "${LOADED[@]}"; do sudo modprobe -r "$m" 2>/dev/null; done
    left="$(comm -13 <(echo "$MODS_BEFORE") <(lsmod | awk 'NR>1 {print $1}' | sort) | tr '\n' ' ')"
    [[ -z "$left" ]] || echo "WARNING: modules still loaded that were not before: $left" | tee -a "$OUT/host.txt"
    sleep 2
    now="$(basename "$(readlink -f "$DEV/driver" 2>/dev/null)" 2>/dev/null)"
    echo "restored: driver=$now (was $ORIG_DRV) override='$(cat "$DEV/driver_override")'" | tee -a "$OUT/host.txt"
}
trap restore EXIT

sudo modprobe vfio-pci || exit 3
# unload order: dependents first (vfio_pci before vfio_pci_core before vfio ...)
mapfile -t LOADED < <(comm -13 <(echo "$MODS_BEFORE") <(lsmod | awk 'NR>1 {print $1}' | sort) |
    awk '{o=9} /^vfio_pci$/{o=1} /^vfio_pci_core$/{o=2} /^vfio_iommu_type1$/{o=3} /^vfio$/{o=4} /^iommufd$/{o=5} {print o, $0}' | sort -n | cut -d" " -f2)
echo "modules loaded for the run: ${LOADED[*]:-none}" | tee -a "$OUT/host.txt"
echo vfio-pci | sudo tee "$DEV/driver_override" >/dev/null
[[ -n "$ORIG_DRV" ]] && echo "$BDF" | sudo tee "$DEV/driver/unbind" >/dev/null
echo "$BDF" | sudo tee /sys/bus/pci/drivers_probe >/dev/null
[[ "$(basename "$(readlink -f "$DEV/driver")")" == vfio-pci ]] || { echo "bind to vfio-pci failed" >&2; exit 3; }

cat >"$OUT/events" <<EV
vfio_region_read
vfio_region_write
vfio_pci_read_config
vfio_pci_write_config
vfio_msi_interrupt
vfio_intx_interrupt
vfio_msix_vector_do_use
vfio_msix_vector_release
vfio_msix_enable
vfio_msix_disable
vfio_msi_enable
vfio_msi_disable
vfio_intx_enable
vfio_intx_disable
vfio_pci_reset*
vfio_pci_hot_reset*
serial_write
EV
# x-no-mmap: BAR accesses trap; x-no-kvm-*: interrupts pass through QEMU so
# each one is traced (vfio_msi_interrupt / vfio_intx_interrupt)
sudo timeout "$TIMEOUT" "$QEMU" -name "hwtrace-$BDF" -machine q35,accel=kvm -cpu host -smp 2 -m "$MEM" \
    -display none -nodefaults -no-reboot -msg timestamp=on \
    -trace events="$OUT/events",file="$OUT/trace.log" \
    -kernel "$KERNEL" -initrd "$INITRD" \
    -append "console=ttyS0 panic=-1 printk.time=1 ${APPEND:-}" \
    -serial file:"$OUT/serial.log" \
    -device pcie-root-port,id=rp1,chassis=1,slot=1 \
    -device vfio-pci,host="$BDF",bus=rp1,x-no-mmap=on,x-no-kvm-msi=on,x-no-kvm-msix=on,x-no-kvm-intx=on \
    2>"$OUT/qemu.stderr"
echo "qemu rc=$?" | tee -a "$OUT/host.txt"
sudo chown -R "$(id -u):$(id -g)" "$OUT"
