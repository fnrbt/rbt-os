#!/bin/sh
# acpi (guest): list every namespace ACPI device the way the OS logs them,
# the GPE states, then wait for the host's power-button press (QMP
# system_powerdown) and report the fixed-event count.
for d in /sys/bus/acpi/devices/*; do
    [ -f "$d/path" ] || continue
    h=$(cat "$d/hid" 2>/dev/null); [ -n "$h" ] || h=-
    s=$(cat "$d/status" 2>/dev/null); [ -n "$s" ] || s=-
    echo "ADEV $(cat "$d/path") $h $s"
done
echo "ADEV-END"
for f in /sys/firmware/acpi/interrupts/gpe[0-9A-F][0-9A-F]; do
    [ -f "$f" ] || continue
    g=${f##*/gpe}
    st=invalid
    for w in $(cat "$f"); do
        case "$w" in enabled|disabled|wake_enabled|invalid) st=$w ;; esac
    done
    echo "AGPE $g $st"
done
# thermal zones (ACPI thermal driver): temp + trip points, millidegrees C
for z in /sys/class/thermal/thermal_zone*; do
    [ "$(cat "$z/type" 2>/dev/null)" = acpitz ] || continue
    line="ATZ $(cat "$z/device/path" 2>/dev/null) temp=$(cat "$z/temp" 2>/dev/null)"
    k=0
    for t in "$z"/trip_point_*_type; do
        [ -f "$t" ] || continue
        ty=$(cat "$t")
        if [ "$ty" = active ]; then ty=active$k; k=$((k + 1)); fi
        line="$line $ty=$(cat "${t%_type}_temp")"
    done
    echo "$line"
done
# ACPI power supplies (ac / battery drivers)
for ps in /sys/class/power_supply/*; do
    [ -f "$ps/type" ] || continue
    case "$(cat "$ps/type")" in Mains|Battery) ;; *) continue ;; esac
    line="APS ${ps##*/}"
    for k in online present status energy_full_design energy_full energy_now power_now \
             charge_full_design charge_full charge_now current_now voltage_now voltage_min_design capacity; do
        [ -f "$ps/$k" ] && line="$line $k=$(cat "$ps/$k" 2>/dev/null)"
    done
    echo "$line"
done
# cpuidle states of cpu0 (acpi_idle from _CST): "ACST <name> <latency> <desc>"
echo "ACSTDRV $(cat /sys/devices/system/cpu/cpuidle/current_driver 2>/dev/null || echo none)"
for st in /sys/devices/system/cpu/cpu0/cpuidle/state*; do
    [ -d "$st" ] || continue
    nm=$(cat "$st/name"); [ "$nm" = POLL ] && continue
    echo "ACST $nm $(cat "$st/latency") $(cat "$st/desc")"
done
echo "ACPI-PWRBTN-READY"
n=0
while [ $n -lt 240 ]; do   # up to 120 s: the host injects once it sees READY (slow under load)
    c=$(awk '{print $1; exit}' /sys/firmware/acpi/interrupts/ff_pwr_btn 2>/dev/null)
    [ -n "$c" ] && [ "$c" -gt 0 ] && break
    sleep 0.5; n=$((n + 1))
done
echo "APWRBTN ${c:-0}"
