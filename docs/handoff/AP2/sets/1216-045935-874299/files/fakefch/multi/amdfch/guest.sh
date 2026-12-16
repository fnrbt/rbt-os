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
