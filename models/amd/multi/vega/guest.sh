# BusyBox sh: exercise each bind separately; the host judges both phases.
mount -t debugfs debugfs /sys/kernel/debug 2>/dev/null
D=/sys/bus/pci/devices/$DEV_PCI
DRIVER=/sys/bus/pci/drivers/amdgpu

check_bind() {
    phase=$1
    [ "$(readlink -f "$D/driver")" = "$DRIVER" ] || {
        echo "AMD $phase: amdgpu not bound"
        return 1
    }
    echo "AMD $phase driver: amdgpu"
    g=
    for d in /sys/kernel/debug/dri/*; do
        [ -r "$d/name" ] && grep -qF "$DEV_PCI" "$d/name" && { g=$d; break; }
    done
    [ -r "$g/amdgpu_test_ib" ] && [ -r "$g/amdgpu_fence_info" ] || {
        echo "AMD $phase: debugfs ring tests unavailable"
        return 1
    }
    # Capture the exit status of the debugfs read, not that of sed.
    result=$(cat "$g/amdgpu_test_ib" 2>&1)
    rc=$?
    printf '%s\n' "$result" | sed "s/^/AMD $phase test_ib: /"
    [ "$rc" -eq 0 ] || return "$rc"
    sleep 1
    result=$(cat "$g/amdgpu_fence_info") || return 1
    printf '%s\n' "$result" | sed "s/^/AMD $phase fence: /"
}

[ -r /sys/firmware/acpi/tables/VFCT ] && echo "AMD acpi VFCT: present"
check_bind first || exit 1

case " $(cat /proc/cmdline) " in
    *" fakeamd.rebind=0 "*) exit 0 ;;
esac

# No PCI reset or module reload: exercise the same device instance.
printf '<6>fakeamd %s: unbind/rebind\n' "$DEV_PCI" > /dev/kmsg || exit 1
echo "$DEV_PCI" > "$DRIVER/unbind" && [ ! -L "$D/driver" ] || exit 1
# Keep both boundaries in kmsg: a deferred printk from unbind can split a
# userspace serial line, even after the sysfs write has returned.
printf '<6>fakeamd %s: unbound\n' "$DEV_PCI" > /dev/kmsg || exit 1
echo "$DEV_PCI" > "$DRIVER/bind" || exit 1
check_bind rebind
