# fakehid ELAN touchpad guest side (busybox sh). Prints the lines elan_verdict.py reads.
pd=/sys/bus/pci/devices/$DEV_PCI
case ",$DEV_ARG," in *,gpio,*) echo "[fakehid] irqmode=gpio" ;; *) echo "[fakehid] irqmode=apic" ;; esac
echo "[fakehid] lpss driver=$(basename "$(readlink $pd/driver)" 2>/dev/null) runtime=$(cat $pd/power/runtime_status 2>/dev/null)"
i=0
while [ $i -lt 20 ]; do
    ls /sys/bus/i2c/drivers/elan_i2c/ 2>/dev/null | grep -q ':' && break
    sleep 1; i=$((i + 1))
done
for d in /sys/bus/i2c/devices/*; do
    drv=$(basename "$(readlink "$d/driver" 2>/dev/null)" 2>/dev/null)
    echo "[fakehid] i2c $(basename $d) name=$(cat $d/name 2>/dev/null) driver=$drv wakeup=$(cat $d/power/wakeup 2>/dev/null)"
done
for a in /sys/bus/acpi/devices/*; do
    case "$(cat $a/hid 2>/dev/null)" in ELAN*) echo "[fakehid] acpi $(basename $a) path=$(cat $a/path) status=$(cat $a/status 2>/dev/null)";; esac
done
/bin/evcap list
# capture first: the model starts its gesture script 500 ms after the resume
/bin/evcap capture "Elan Touchpad" notrigger 2500 60 >/evcap-elan.txt 2>&1 &
cap=$!
stick=
if grep -q 'Elan TrackPoint' /sys/class/input/event*/device/name; then
    /bin/evcap capture "Elan TrackPoint" notrigger 2500 60 >/evcap-stick.txt 2>&1 &
    stick=$!
fi
sleep 1
echo 1 >/sys/module/suspend/parameters/pm_test_delay 2>/dev/null
if echo devices >/sys/power/pm_test 2>/dev/null; then
    echo "[fakehid] suspend start"
    echo freeze >/sys/power/state; rc=$?
    echo "[fakehid] suspend done rc=$rc"
    echo none >/sys/power/pm_test
else
    echo "[fakehid] suspend unavailable (no /sys/power/pm_test)"
fi
wait $cap
cat /evcap-elan.txt
if [ -n "$stick" ]; then
    wait "$stick"
    sed 's/^EVCAP /STICK /' /evcap-stick.txt
fi
echo "[fakehid] interrupts:"; grep -E "i2c|ELAN|idma|INTC|gpio|CPU" /proc/interrupts
