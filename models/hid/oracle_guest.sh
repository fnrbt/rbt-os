#!/bin/sh
# Guest side of the fakehid Linux oracle (busybox sh).  Loads the stock
# drivers, unloads/reloads them, suspends and resumes, then runs the device's
# base guest script (multi/<DEV>/guest.sh) and finally unloads the stack again
# (teardown).  Prints "[t] NAME OK|FAIL detail".
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
say() { echo "[t] $*"; }
wait_for() { n=$2; while [ "$n" -gt 0 ]; do eval "$1" && return 0; sleep 0.2; n=$((n - 1)); done; return 1; }
drv_of() { basename "$(readlink "$1/driver" 2>/dev/null)" 2>/dev/null; }
pd=/sys/bus/pci/devices/$DEV_PCI

load() {     # load MODULE.ko with its recorded options
    # shellcheck disable=SC2046
    insmod "/mods/$1" $(sed -n "s/^$1 //p" /mods/order)
}

unload() {   # remove the RELOAD modules; list = the order to load them again, err = what failed
    err=""; list=""
    for m in $RELOAD; do
        [ -e "/mods/$m.ko" ] || { err="$err $m-not-a-module"; continue; }
        rmmod "$m" || err="$err rmmod-$m"
        list="$m $list"
    done
    [ -z "$err" ] || return 1
    wait_for 'gone >/dev/null 2>&1' 25 || { err=" devices still bound after rmmod"; return 1; }
}

# RELOAD: modules to cycle, consumers first.  bound: the stack is up.
# gone: nothing of it is left bound.  up_info: what the drivers read back
# from the device, compared before and after.
case $DEV in
touchpad)
    RELOAD="hid-multitouch i2c-hid-acpi i2c-hid intel-lpss-pci intel-lpss idma64"
    bound() { [ "$(drv_of $pd)" = intel-lpss ] && ls -d /sys/bus/hid/drivers/hid-multitouch/0018:* && grep -q Touchpad /sys/class/input/event*/device/name; }
    gone() { [ ! -e $pd/driver ] && ! ls -d /sys/bus/hid/devices/0018:* && ! grep -q Touchpad /sys/class/input/event*/device/name; }
    up_info() { for d in /sys/bus/hid/devices/0018:*; do basename "$d" | cut -d. -f1; md5sum <"$d/report_descriptor"; done; } ;;
elan)
    RELOAD="elan_i2c intel-lpss-pci intel-lpss idma64"
    bound() { [ "$(drv_of $pd)" = intel-lpss ] && ls -d /sys/bus/i2c/drivers/elan_i2c/i2c-* && grep -q 'Elan Touchpad' /sys/class/input/event*/device/name; }
    gone() { [ ! -e $pd/driver ] && ! ls -d /sys/bus/i2c/drivers/elan_i2c/i2c-* && ! grep -q 'Elan Touchpad' /sys/class/input/event*/device/name; }
    up_info() { for d in /sys/bus/i2c/drivers/elan_i2c/i2c-*; do cat "$d/firmware_version" "$d/sample_version" "$d/iap_version" "$d/product_id"; done; } ;;
ec)
    # ec.c, battery, ac and button are built in; the hotkey consumers are modules
    RELOAD="intel-hid video ec_sys"
    bound() { grep -q 'Intel HID events' /sys/class/input/event*/device/name && grep -q 'Video Bus' /sys/class/input/event*/device/name; }
    gone() { ! grep -q -e 'Intel HID events' -e 'Video Bus' /sys/class/input/event*/device/name; }
    up_info() { cd /sys/class/power_supply/BAT0 && cat manufacturer model_name energy_full capacity; cd /; } ;;
esac

while read -r m args; do
    # shellcheck disable=SC2086
    insmod "/mods/$m" $args || say "insmod FAIL $m"
done </mods/order
if wait_for 'bound >/dev/null 2>&1' 75; then
    I0=$(up_info 2>&1 | tr '\n' ' ')
    say "probe OK $I0"
else
    say "probe FAIL stack not bound: pci-driver=$(drv_of $pd) hid=$(ls /sys/bus/hid/devices 2>/dev/null | tr '\n' ' ')"
fi

if has reload; then
    if ! unload; then say "reload FAIL$err"
    else
        for m in $list; do load "$m.ko" || err="$err insmod-$m"; done
        if [ -z "$err" ] && wait_for 'bound >/dev/null 2>&1' 75; then
            I1=$(up_info 2>&1 | tr '\n' ' ')
            if [ "$I0" = "$I1" ]; then say "reload OK $list: identical device data after re-probe"
            else say "reload FAIL device data changed: '$I0' -> '$I1'"; fi
        else say "reload FAIL$err stack not bound again"; fi
    fi
fi

if has suspend; then
    # s2idle down to and including the noirq phase, where PCI functions go to
    # D3hot ("devices" would stop before it), then back without a wake source
    echo 1 >/sys/module/suspend/parameters/pm_test_delay
    if echo platform >/sys/power/pm_test && echo freeze >/sys/power/state; then
        echo none >/sys/power/pm_test
        sleep 1
        I2=$(up_info 2>&1 | tr '\n' ' ')
        if bound >/dev/null 2>&1 && [ "$I0" = "$I2" ]; then say "suspend OK still bound, same device data"
        else say "suspend FAIL after resume: '$I0' -> '$I2'"; fi
    else
        echo none >/sys/power/pm_test
        say "suspend FAIL the kernel refused or aborted the suspend"
    fi
fi

if has base; then
    timeout 150 sh /bin/base_guest.sh
    rc=$?
    # the base judge reads the captured data; here only a hang counts
    if [ $rc -eq 143 ] || [ $rc -eq 124 ]; then say "base FAIL guest script timed out"; else say "base OK rc=$rc"; fi
fi
if has teardown; then
    if unload; then say "teardown OK unloaded, nothing left bound"; else say "teardown FAIL$err"; fi
fi
say "end OK"
