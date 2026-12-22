#!/bin/sh
# Guest side of the fakeamd Linux oracle (BusyBox sh, stock amdgpu.ko).
# Emits "[t] <test> OK|FAIL <detail>" plus the raw debugfs and render output of
# each phase ("ib|", "fence|", "render|" prefixes); oracle_verdict.py judges both.
D=/sys/bus/pci/devices/$DEV_PCI
DRIVER=/sys/bus/pci/drivers/amdgpu
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
say() { echo "[t] $*"; }
mark() { echo "<6>amdoracle: phase $1" >/dev/kmsg; }
bound() { [ "$(readlink -f "$D/driver")" = "$DRIVER" ]; }

load_modules() {
    while read -r m; do
        n=$(echo "${m%.ko}" | tr - _)
        grep -q "^$n " /proc/modules && continue
        insmod "/mods/$m" || { say "$1 FAIL insmod-$m"; return 1; }
    done </mods/order
}

# The driver must be usable, not only bound: IB tests, fences, real submissions.
exercise() {
    phase=$1
    bound || { say "$phase FAIL amdgpu-not-bound"; return 1; }
    g=
    for d in /sys/kernel/debug/dri/*; do
        [ -r "$d/name" ] && grep -qF "$DEV_PCI" "$d/name" && [ -r "$d/amdgpu_test_ib" ] && { g=$d; break; }
    done
    [ -n "$g" ] || { say "$phase FAIL no-amdgpu-debugfs"; return 1; }
    out=$(cat "$g/amdgpu_test_ib" 2>&1); rc=$?
    echo "$out" | sed "s/^/$phase ib| /"
    [ "$rc" -eq 0 ] || { say "$phase FAIL amdgpu_test_ib-read-rc=$rc"; return 1; }
    node=
    for r in "$D"/drm/renderD*; do [ -c "/dev/dri/${r##*/}" ] && node=/dev/dri/${r##*/}; done
    [ -n "$node" ] || { say "$phase FAIL no-render-node"; return 1; }
    out=$(/bin/vega-cross-engine "$node" 2>&1); rc=$?
    echo "$out" | sed "s/^/$phase render| /"
    [ "$rc" -eq 0 ] || { say "$phase FAIL render-rc=$rc"; return 1; }
    sleep 1
    sed "s/^/$phase fence| /" "$g/amdgpu_fence_info"
    irqs=$(awk '/amdgpu/ { n = 0; for (i = 2; i <= NF && $i ~ /^[0-9]+$/; i++) n += $i; print n, $0 }' /proc/interrupts | head -n 1 | tr -s ' ')
    say "$phase OK node=$node irq=[$irqs] $2"
}

echo "[oracle] kernel $(uname -r)"

if has navi22; then
    [ -s /mods/order ] && { load_modules navi22; sleep 1; }
    sh /bin/navi22_guest.sh
    say "navi22 $([ $? -eq 0 ] && echo OK || echo FAIL) guest-script"
    exit 0
fi

if has pci; then
    if [ -r "$D/vendor" ]; then
        say "pci OK id=$(cat "$D/vendor"):$(cat "$D/device") class=$(cat "$D/class") bar=$(head -n 6 "$D/resource" | tr '\n' ';')"
    else
        say "pci FAIL $DEV_PCI-missing"; exit 0
    fi
fi

mark probe
load_modules probe || exit 0
exercise probe || exit 0

if has rebind; then
    mark rebind-down
    echo "$DEV_PCI" >"$DRIVER/unbind"
    if [ -L "$D/driver" ]; then say "rebind FAIL still-bound"; else
        mark rebind
        echo "$DEV_PCI" >"$DRIVER/bind"
        exercise rebind || exit 0
    fi
fi

if has reload; then
    mark reload-down
    if ! rmmod amdgpu; then say "reload FAIL rmmod"; else
        mark reload
        load_modules reload && exercise reload || exit 0
    fi
fi

if has suspend; then
    mark suspend
    echo devices >/sys/power/pm_test
    echo mem >/sys/power/state; rc=$?
    echo none >/sys/power/pm_test
    [ "$rc" -eq 0 ] || { say "suspend FAIL state-write-rc=$rc"; exit 0; }
    exercise suspend || exit 0
fi

if has s3; then
    mark s3
    if ! grep -qw deep /sys/power/mem_sleep; then say "s3 FAIL no-ACPI-S3"; else
        echo deep >/sys/power/mem_sleep
        before=$(cat /sys/power/suspend_stats/success)
        # Debian/Ubuntu busybox has no rtcwake: arm the RTC alarm directly.
        echo 0 >/sys/class/rtc/rtc0/wakealarm; echo +5 >/sys/class/rtc/rtc0/wakealarm
        echo mem >/sys/power/state; rc=$?
        after=$(cat /sys/power/suspend_stats/success)
        [ "$rc" -eq 0 ] && [ "$after" -gt "$before" ] || { say "s3 FAIL state-write-rc=$rc success=$before->$after"; exit 0; }
        exercise s3 || exit 0
    fi
fi

if has hang; then
    # An IB waiting for a value nobody writes: Linux must time out and reset
    # the queue (gfx: CP_VMID_RESET through the KIQ; compute: UNMAP_QUEUES).
    mark hang
    for r in "$D"/drm/renderD*; do node=/dev/dri/${r##*/}; done
    for ip in gfx compute; do
        out=$(/bin/vega-cross-engine "$node" hang-$ip 2>&1); rc=$?
        echo "$out" | sed "s/^/hang job| /"
        [ "$rc" -eq 0 ] || { say "hang FAIL $ip rc=$rc"; exit 0; }
    done
    mark hang-after
    exercise hang || exit 0
fi

if has recover; then
    mark recover
    g=
    for d in /sys/kernel/debug/dri/*; do [ -r "$d/amdgpu_gpu_recover" ] && { g=$d; break; }; done
    if [ -z "$g" ]; then say "recover FAIL no-amdgpu_gpu_recover"; else
        out=$(cat "$g/amdgpu_gpu_recover" 2>&1); rc=$?
        [ "$rc" -eq 0 ] || { say "recover FAIL rc=$rc $out"; exit 0; }
        exercise recover "$(echo "$out" | tr '\n' ' ')"
    fi
fi
mark done
