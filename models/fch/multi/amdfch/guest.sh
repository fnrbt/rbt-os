# fakefch guest side (busybox sh). Prints the lines verdict_fch.py reads.
echo "[fakefch] irqlines=$(case ",$DEV_ARG," in *,separate,*) echo separate;; *) echo shared;; esac)"
for a in /sys/bus/acpi/devices/AMDI0030:* /sys/bus/acpi/devices/AMDI0010:*; do
    [ -e "$a" ] || continue
    pd=$a/physical_node
    drv=$(basename "$(readlink $pd/driver 2>/dev/null)" 2>/dev/null)
    echo "[fakefch] acpi $(basename $a) status=$(cat $a/status 2>/dev/null) driver=$drv"
done
i=0
while [ $i -lt 20 ]; do
    ls /sys/bus/hid/devices/*/driver >/dev/null 2>&1 && break
    sleep 1; i=$((i + 1))
done
for g in /sys/class/gpio/gpiochip* /sys/bus/gpio/devices/gpiochip*; do
    [ -e "$g" ] || continue
    echo "[fakefch] gpiochip $(basename $g) label=$(cat $g/label 2>/dev/null) ngpio=$(cat $g/ngpio 2>/dev/null) dev=$(basename "$(dirname "$(readlink -f $g)")")"
done
for d in /sys/bus/i2c/devices/*; do
    drv=$(basename "$(readlink "$d/driver" 2>/dev/null)" 2>/dev/null)
    echo "[fakefch] i2c $(basename $d) name=$(cat $d/name 2>/dev/null) driver=$drv parent=$(basename "$(dirname "$(readlink -f $d)")")"
done
for d in /sys/bus/hid/devices/*; do
    drv=$(basename "$(readlink "$d/driver" 2>/dev/null)" 2>/dev/null)
    echo "[fakefch] hid $(basename $d) driver=$drv"
done
/bin/evcap list
/bin/evcap capture Touchpad trigger 2000 120
echo "[fakefch] interrupts:"; grep -E "amd_gpio|pinctrl_amd|AMDI|i2c|SYNA|CPU" /proc/interrupts
[ -r /sys/kernel/debug/gpio ] && { echo "[fakefch] debugfs-gpio:"; grep -E "pin9 |#9|GPIO_9|pin 9" /sys/kernel/debug/gpio | head -5; }
# Unbind/rebind cycles of the touchpad's DesignWare controller: the driver
# re-probes the controller (reset, COMP_PARAM/COMP_TYPE checks, FIFO sizing)
# and i2c-hid re-runs its probe (HID descriptor, RESET, report descriptor)
# against the model each time.  verdict_fch.py "rebind" checks both re-bind.
tpctl=""
for c in /sys/bus/i2c/devices/i2c-SYNA*; do
    [ -e "$c" ] || continue
    tpctl=$(basename "$(dirname "$(dirname "$(readlink -f "$c")")")")
done
k=1
while [ -n "$tpctl" ] && [ $k -le 2 ]; do
    echo "$tpctl" > /sys/bus/platform/drivers/i2c_designware/unbind 2>/dev/null
    sleep 1
    gone=$(ls /sys/bus/hid/devices 2>/dev/null | wc -l)
    echo "$tpctl" > /sys/bus/platform/drivers/i2c_designware/bind 2>/dev/null
    i=0
    while [ $i -lt 20 ]; do
        ls /sys/bus/hid/devices/*/driver >/dev/null 2>&1 && break
        sleep 1; i=$((i + 1))
    done
    ctl=$(basename "$(readlink /sys/bus/platform/devices/$tpctl/driver 2>/dev/null)" 2>/dev/null)
    hd=""
    for d in /sys/bus/hid/devices/*; do
        [ -e "$d/driver" ] && hd="$hd$(basename "$(readlink "$d/driver")"),"
    done
    echo "[fakefch] rebind $k ctl=$tpctl driver=$ctl hid-while-unbound=$gone hid=$hd"
    k=$((k + 1))
done
/bin/evcap list
# PMC (when the SSDT has the uPEP device): amd_pmc on the AMD root complex,
# SMU version, two s2idle cycles (RTC alarm armed), then the residency Linux
# reports (suspend_stats, debugfs smu_fw_info / s0ix_stats) and the STB
# markers amd_pmc wrote through SMN.  verdict_fch.py "pmc-*" checks these.
for p in /sys/bus/acpi/devices/AMDI0005:00 /sys/bus/acpi/devices/AMDI0006:00; do
    [ -e "$p" ] || continue
    pd=$(basename "$p")
    P=/sys/bus/platform/devices/$pd
    R=/sys/bus/pci/devices/0000:00:00.0
    echo "[fakefch] pmc acpi $pd status=$(cat $p/status 2>/dev/null) driver=$(basename "$(readlink $P/driver 2>/dev/null)" 2>/dev/null)"
    echo "[fakefch] pmc root vendor=$(cat $R/vendor) device=$(cat $R/device) class=$(cat $R/class)"
    v=absent; [ -e $P/smu_fw_version ] && v=$(cat $P/smu_fw_version 2>&1)
    pg=absent; [ -e $P/smu_program ] && pg=$(cat $P/smu_program 2>&1)
    echo "[fakefch] pmc smu_fw_version=$v smu_program=$pg"
    grep -qs debugfs /proc/mounts || mount -t debugfs none /sys/kernel/debug
    D=/sys/kernel/debug/amd_pmc
    S=/sys/power/suspend_stats
    fadt_flags=$(od -An -tx4 -j112 -N4 /sys/firmware/acpi/tables/FACP | tr -d ' ')
    echo "[fakefch] pmc fadt-flags=$fadt_flags"
    echo s2idle > /sys/power/mem_sleep || exit 1
    echo "[fakefch] pmc mem_sleep=$(cat /sys/power/mem_sleep) state=$(cat /sys/power/state)"
    [ -w /sys/power/pm_debug_messages ] && echo 1 > /sys/power/pm_debug_messages
    hw() { if [ -e "$S/$1" ]; then cat "$S/$1"; else echo absent; fi; }
    A=/sys/class/rtc/rtc0/wakealarm
    c=1
    while [ $c -le 2 ]; do
        s0=$(cat "$S/success")
        n0=$(dmesg | wc -l)
        echo 0 > "$A" && echo +5 > "$A" || exit 1
        alarm=$(cat "$A") || exit 1
        case "$alarm" in ''|*[!0-9]*) echo "RTC alarm was not armed"; exit 1;; esac
        echo "[fakefch] pmc $c rtc alarm=$alarm"
        u0=$(cut -d' ' -f1 /proc/uptime)
        echo mem > /sys/power/state; rc=$?
        u1=$(cut -d' ' -f1 /proc/uptime)
        echo "[fakefch] pmc s2idle $c rc=$rc success=$s0->$(cat "$S/success") last_hw_sleep=$(hw last_hw_sleep) total_hw_sleep=$(hw total_hw_sleep) max_hw_sleep=$(hw max_hw_sleep)"
        echo "[fakefch] pmc $c slept uptime $u0 -> $u1"
        dmesg | tail -n +$((n0 + 1)) | grep -iE "PM: suspend (entry|exit)|wakeup|wake up|fixed event|irq.*wake" | sed "s/^/[fakefch] pmc $c suspend: /"
        for f in smu_fw_info s0ix_stats amd_pmc_idlemask; do
            cat $D/$f 2>&1 | grep -v '^$' | sed "s/^/[fakefch] pmc $c $f: /"
        done
        c=$((c + 1))
    done
    if [ -r $D/stb_read ]; then
        od -An -tx4 -v $D/stb_read > /stb.txt 2>/dev/null
        echo "[fakefch] pmc stb prepare=$(grep -o c6000001 /stb.txt | wc -l) restore=$(grep -o c6000002 /stb.txt | wc -l) check=$(grep -o c6000003 /stb.txt | wc -l)"
    else
        echo "[fakefch] pmc stb absent"
    fi
done
