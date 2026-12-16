# busybox sh: exercise amdgpu on the device and report what it saw; the host
# side (harness/amd_verdict.py) judges.  Every line starts with "AMD ".
mount -t debugfs debugfs /sys/kernel/debug 2>/dev/null
D=/sys/bus/pci/devices/$DEV_PCI
echo "AMD driver: $(basename "$(readlink -f $D/driver 2>/dev/null)" 2>/dev/null)"
ls /dev/dri 2>/dev/null | sed 's/^/AMD dri: /'
for f in $D/mem_info_vram_total $D/mem_info_gtt_total $D/vbios_version $D/gpu_busy_percent; do
    [ -r "$f" ] && echo "AMD $(basename $f): $(cat $f)"
done
[ -r /sys/firmware/acpi/tables/VFCT ] && echo "AMD acpi VFCT: present" || echo "AMD acpi VFCT: missing"
# debugfs directory of this device (dri/<minor> whose name matches the BDF)
G=""
for d in /sys/kernel/debug/dri/*; do
    [ -r "$d/name" ] && grep -q "$DEV_PCI" "$d/name" 2>/dev/null && { G=$d; break; }
done
[ -n "$G" ] || G=$(ls -d /sys/kernel/debug/dri/$DEV_PCI 2>/dev/null)
echo "AMD debugfs: ${G:-none}"
if [ -n "$G" ]; then
    [ -r $G/amdgpu_firmware_info ] && sed 's/^/AMD fw: /' $G/amdgpu_firmware_info
    # amdgpu's own IB tests on every ring (runs them again, on demand)
    [ -r $G/amdgpu_test_ib ] && cat $G/amdgpu_test_ib 2>&1 | sed 's/^/AMD test_ib: /'
    sleep 1
    # every emitted fence must have signalled
    [ -r $G/amdgpu_fence_info ] && sed 's/^/AMD fence: /' $G/amdgpu_fence_info
fi
# Driver unbind/rebind cycle: the model must come back to the same state
# (PSP ring re-created, firmware reloaded, rings re-tested) without a reset.
case " $(cat /proc/cmdline) " in *" fakeamd.rebind=0 "*) AMD_REBIND=0 ;; esac
if [ "${AMD_REBIND:-1}" = 1 ] && [ -e /sys/bus/pci/drivers/amdgpu/unbind ]; then
    echo "$DEV_PCI" > /sys/bus/pci/drivers/amdgpu/unbind 2>/dev/null && echo "AMD rebind: unbound"
    sleep 1
    echo "$DEV_PCI" > /sys/bus/pci/drivers/amdgpu/bind 2>/dev/null && echo "AMD rebind: bound"
    sleep 3
    echo "AMD rebind driver: $(basename "$(readlink -f $D/driver 2>/dev/null)" 2>/dev/null)"
    if [ -n "$G" ] && [ -r $G/amdgpu_test_ib ]; then
        cat $G/amdgpu_test_ib 2>&1 | sed 's/^/AMD rebind test_ib: /'
    fi
fi
