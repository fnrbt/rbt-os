#!/bin/sh
# Guest side of the AMD FCH Linux oracle (busybox sh).  Loads the stock
# drivers, checks a GPIO pad through pinctrl-amd, reloads the touchpad stack,
# suspends and resumes the devices, then runs multi/amdfch/guest.sh.
# Prints "[t] NAME OK|FAIL detail".
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
say() { echo "[t] $*"; }
wait_for() { n=$2; while [ "$n" -gt 0 ]; do eval "$1" && return 0; sleep 0.2; n=$((n - 1)); done; return 1; }
drv_of() { basename "$(readlink "$1/driver" 2>/dev/null)" 2>/dev/null; }
bound() {
    ls -d /sys/bus/hid/drivers/hid-multitouch/0018:* >/dev/null 2>&1 &&
        grep -q Touchpad /sys/class/input/event*/device/name 2>/dev/null
}
gone() { ! ls -d /sys/bus/hid/devices/0018:* >/dev/null 2>&1; }
info() { for d in /sys/bus/hid/devices/0018:*; do basename "$d" | cut -d. -f1; md5sum <"$d/report_descriptor"; done | tr '\n' ' '; }

while read -r m args; do
    # shellcheck disable=SC2086
    insmod "/mods/$m" $args || say "insmod FAIL $m"
done </mods/order
gpio=$(drv_of /sys/bus/platform/devices/AMDI0030:00)
if wait_for bound 75 && [ "$gpio" = amd_gpio ]; then
    I0=$(info)
    say "probe OK $I0"
else
    say "probe FAIL gpio=$gpio i2c=$(drv_of /sys/bus/platform/devices/AMDI0010:00) hid=$(ls /sys/bus/hid/devices 2>/dev/null | tr '\n' ' ')"
fi

if has gpio; then
    # An unused pad through pinctrl-amd: output drives PinSts, input reads the
    # (undriven, pulled-up) pad.
    chip=""
    for c in /sys/class/gpio/gpiochip*; do [ "$(cat "$c/label" 2>/dev/null)" = AMDI0030:00 ] && chip=$c; done
    if [ -z "$chip" ]; then say "gpio FAIL no AMDI0030 gpiochip in sysfs"
    else
        n=$(($(cat "$chip/base") + 40)); g=/sys/class/gpio/gpio$n; got=""
        echo $n >/sys/class/gpio/export
        for d in low high low in; do
            echo $d >$g/direction && got="$got$d=$(cat $g/value) " || got="$got$d=error "
        done
        regs=$(grep -c . /sys/kernel/debug/gpio)
        echo $n >/sys/class/gpio/unexport
        if [ "$got" = "low=0 high=1 low=0 in=1 " ]; then say "gpio OK pin 40 $got(debugfs $regs lines)"
        else say "gpio FAIL pin 40 $got"; fi
    fi
fi

if has reload; then
    err=""
    for m in hid-multitouch i2c-hid-acpi i2c-hid; do rmmod "$m" || err="$err rmmod-$m"; done
    if [ -n "$err" ]; then say "reload FAIL$err"
    elif ! wait_for gone 25; then say "reload FAIL HID device still there after rmmod"
    else
        for m in i2c-hid i2c-hid-acpi hid-multitouch; do insmod /mods/$m.ko || err="$err insmod-$m"; done
        if [ -z "$err" ] && wait_for bound 75 && [ "$(info)" = "$I0" ]; then say "reload OK identical device data after re-probe"
        else say "reload FAIL$err '$I0' -> '$(info)'"; fi
    fi
fi

if has suspend; then
    # every device's suspend and resume callbacks, without a wake source
    echo 1 >/sys/module/suspend/parameters/pm_test_delay
    if echo devices >/sys/power/pm_test && echo freeze >/sys/power/state; then
        sleep 1
        if bound && [ "$(info)" = "$I0" ]; then say "suspend OK still bound, same device data"
        else say "suspend FAIL after resume: '$I0' -> '$(info)'"; fi
    else say "suspend FAIL the kernel refused or aborted the suspend"; fi
    echo none >/sys/power/pm_test
fi

if has base; then
    timeout 200 sh /bin/base_guest.sh
    rc=$?
    if [ $rc -eq 143 ] || [ $rc -eq 124 ]; then say "base FAIL guest script timed out"; else say "base OK rc=$rc"; fi
fi
say "end OK"
