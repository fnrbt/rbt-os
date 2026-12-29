# fakehid touchpad guest side (busybox sh). Prints the lines verdict.py reads.
pd=/sys/bus/pci/devices/$DEV_PCI
case ",$DEV_ARG," in *,gpio,*) echo "[fakehid] irqmode=gpio" ;; *) echo "[fakehid] irqmode=apic" ;; esac
echo "[fakehid] lpss driver=$(basename "$(readlink $pd/driver)" 2>/dev/null) runtime=$(cat $pd/power/runtime_status 2>/dev/null) id=$(cat $pd/vendor):$(cat $pd/device)"
i=0
while [ $i -lt 20 ]; do
    ls /sys/bus/hid/devices/*/driver >/dev/null 2>&1 && break
    sleep 1; i=$((i + 1))
done
for d in /sys/bus/i2c/devices/*; do
    drv=$(basename "$(readlink "$d/driver" 2>/dev/null)" 2>/dev/null)
    echo "[fakehid] i2c $(basename $d) name=$(cat $d/name 2>/dev/null) driver=$drv"
done
for d in /sys/bus/hid/devices/*; do
    drv=$(basename "$(readlink "$d/driver" 2>/dev/null)" 2>/dev/null)
    echo "[fakehid] hid $(basename $d) driver=$drv"
done
for a in /sys/bus/acpi/devices/*; do
    case "$(cat $a/hid 2>/dev/null)" in PNP0C50|DLL*) echo "[fakehid] acpi $(basename $a) path=$(cat $a/path) status=$(cat $a/status 2>/dev/null)";; esac
done
/bin/evcap list
/bin/evcap capture Touchpad trigger 2000 120
echo "[fakehid] interrupts:"; grep -E "i2c|DLL|idma|INTC|INT34|gpio|CPU" /proc/interrupts
for g in /sys/bus/gpio/devices/*; do [ -e "$g" ] && echo "[fakehid] gpiochip $(basename $g) dev=$(basename "$(dirname "$(readlink -f $g)")")"; done
