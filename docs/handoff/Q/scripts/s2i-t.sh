S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackQ
G='echo "[t] before $(cat /proc/uptime)"; echo s2idle >/sys/power/mem_sleep; echo +3 >/sys/class/rtc/rtc0/wakealarm; echo mem >/sys/power/state; echo "[t] after $(cat /proc/uptime) rc=$?"; dmesg | grep -iE "PM: |rtc|ACPI.*wake|s2idle" | tail -20 | sed "s/^/[t] /"; cat /proc/interrupts | grep -i "acpi\|rtc\|  9:\|  8:" | sed "s/^/[t] /"'
cd /home/dave/Dev/fsc/fakegpu/qemu
/home/dave/Dev/fsc/tools/build/b vm --weight 1 -- env QPREFIX=$S/p8 MACHINE=q35 "QEMU_EXTRA=-icount shift=1,sleep=off" NAME=s2i-t TIMEOUT=300 "GUEST_CMD=$G" ./smoke.sh >/dev/null 2>&1
grep -a "^\[t\]" ../runs/Q-s2i-t/qemu.log
