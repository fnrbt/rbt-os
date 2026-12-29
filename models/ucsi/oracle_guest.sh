#!/bin/sh
# Guest side of the fakeucsi Linux oracle (busybox sh).  Drives the model
# through its harness I/O port and through the typec / UCSI user interfaces,
# and records what Linux exposes.  All judging is in oracle_verdict.py.
#   [s] STEP KEY=VALUE      a sysfs value after STEP
#   [r] STEP rc=N ms=T CMD  a user request, its status and duration (guest time)
has() { case " $TESTS " in *" $1 "*) return 0;; esac; return 1; }
wait_for() { n=$2; while [ "$n" -gt 0 ]; do eval "$1" && return 0; sleep 0.2; n=$((n - 1)); done; return 1; }
T=/sys/class/typec
CMD="/sys/kernel/debug/usb/ucsi/USBC000:00/command"
RSP="/sys/kernel/debug/usb/ucsi/USBC000:00/response"

# event CONNECTOR EVENT (FscExports.fs, module Event)
event() {
    printf "\\x0$1\\x0$2" | dd of=/dev/port bs=1 seek=$((HARNESS_PORT)) conv=notrunc 2>/dev/null || echo "[r] event rc=1 ms=0 $1 $2"
}
up_ms() { awk '{printf "%d", $1 * 1000}' /proc/uptime; }
# request STEP FILE VALUE
request() {
    t0=$(up_ms)
    echo "$3" 2>/dev/null >"$2"; rc=$?
    echo "[r] $1 rc=$rc ms=$(($(up_ms) - t0)) $3 > $2"
}
val() { [ -e "$2" ] && echo "[s] $step $1=$(cat "$2" 2>&1)"; }
snap() {
    step=$1
    for c in 1 2; do
        p=port$((c - 1)); d=$T/$p
        [ -d "$d" ] || { echo "[s] $step $p=absent"; continue; }
        for f in power_role data_role power_operation_mode orientation usb_typec_revision usb_power_delivery_revision; do val $p.$f $d/$f; done
        for f in svid vdo; do val $p.alt.$f $d/$p.0/$f; done
        if [ -d "$T/$p-partner" ]; then
            q=$T/$p-partner
            echo "[s] $step $p.partner=yes"
            val $p.partner.modes $q/number_of_alternate_modes
            for f in svid vdo active displayport/pin_assignment displayport/configuration; do val $p.partner.alt.${f##*/} $q/$p-partner.0/$f; done
            for k in source sink; do
                for o in $q/usb_power_delivery/$k-capabilities/*:fixed_supply; do
                    [ -d "$o" ] || continue
                    cur=maximum_current; [ $k = sink ] && cur=operational_current
                    echo "[s] $step $p.partner.$k.$(basename $o | cut -d: -f1)=$(cat $o/voltage) $(cat $o/$cur)"
                done
            done
        else echo "[s] $step $p.partner=no"; fi
        for f in type plug_type; do val $p.cable.$f $T/$p-cable/$f; done
        for f in online status usb_type voltage_now voltage_max current_now current_max; do val $p.psy.$f /sys/class/power_supply/ucsi-source-psy-USBC000:00$c/$f; done
    done
}

while read -r m args; do
    # shellcheck disable=SC2086
    insmod "/mods/$m" $args || echo "[r] insmod rc=1 ms=0 $m"
done </mods/order
wait_for "[ -d $T/port1 ]" 75
sleep 1
echo "[s] idle driver=$(basename "$(readlink /sys/bus/platform/devices/USBC000:00/driver)")"
snap idle

if has plug; then
    event 1 1; wait_for "[ -d $T/port0-partner ]" 25; sleep 4; snap dock
    event 2 2; wait_for "[ -d $T/port1-partner ]" 25; sleep 4; snap monitor
fi
if has roles; then
    request dr-device $T/port0/data_role device; sleep 1; snap dr-device
    request dr-host $T/port0/data_role host; sleep 1; snap dr-host
    request pr-source $T/port0/power_role source; sleep 1; snap pr-source
    request pr-sink $T/port0/power_role sink; sleep 1; snap pr-sink
fi
if has partner-reset; then
    # the dock hard-resets PD, is detached, then comes back
    snap partner-before
    event 1 5; sleep 3; snap partner-reset
    event 1 3; sleep 2; snap partner-detach
    event 1 1; wait_for "[ -d $T/port0-partner ]" 25; sleep 4; snap partner-reattach
fi
if has dp; then
    A=$T/port0-partner/port0-partner.0
    request dp-pin-e $A/displayport/pin_assignment E; sleep 1; snap dp-pin-e
    request dp-exit $A/active no; sleep 1; snap dp-exit
    request dp-enter $A/active yes; sleep 2; snap dp-enter
fi
if has reset; then
    # CONNECTOR_RESET as ucsi_reset_connector() encodes it: bit 23 clear = hard
    # reset from 1.1 on; set = data reset (2.0 only)
    [ $((UCSI_VERSION)) -ge 512 ] && { request data-reset $CMD 0x810003; sleep 3; snap data-reset; }
    request hard-reset $CMD 0x10003; sleep 3; snap hard-reset
fi
if has faults; then
    event 1 4; sleep 2; snap overcurrent
    # the PPM then fails a command with a CC communication error: -ECOMM
    event 1 8; request cmd-error $CMD 0x6; sleep 1
    request cmd-ok $CMD 0x6
    echo "[s] cmd-ok response=$(cat $RSP 2>&1)"
    request oc-recover $CMD 0x10003; sleep 3; snap oc-recover
fi
if has replug; then
    event 1 9; sleep 5; snap replug
fi
if has unplug; then
    event 2 3; sleep 2; snap unplug
fi
if has reload; then
    rmmod ucsi_acpi; echo "[r] rmmod rc=$? ms=0 ucsi_acpi"
    sleep 1; echo "[s] rmmod ports=$(ls $T | wc -l)"
    insmod /mods/ucsi_acpi.ko; echo "[r] reinsmod rc=$? ms=0 ucsi_acpi"
    wait_for "[ -d $T/port1 ]" 75; sleep 5; snap reload
fi
if has suspend; then
    # every device's suspend and resume callbacks, without a wake source
    echo 1 >/sys/module/suspend/parameters/pm_test_delay
    echo devices >/sys/power/pm_test
    request suspend /sys/power/state freeze
    echo none >/sys/power/pm_test
    sleep 3; snap suspend
    event 1 3; sleep 2; snap after-resume-unplug
fi
echo "[s] interrupts sci=$(awk '/acpi$/ {n = 0; for (i = 2; i <= NF; i++) if ($i ~ /^[0-9]+$/) n += $i; print n}' /proc/interrupts)"
echo "[s] end done=yes"
