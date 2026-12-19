#!/bin/sh
# gpupm (guest): display power management as i915 runs it with its defaults:
# DMC loaded, DC5/DC6 while the eDP panel self-refreshes, PSR states through
# fbcon writes, runtime suspend (DC9 + PCI D3hot) and resume, a fresh modeset.
# Prints "[g2] ..." lines judged by check.py.
[ -e /dev/dri/card0 ] || { echo "[g2] no /dev/dri/card0"; exit 1; }
/bin/drm_kms_probe /dev/dri/card0 -1 &
KMS_PID=$!
n=0; while [ ! -e /kms_ready ] && [ "$n" -lt 120 ]; do sleep 1; n=$((n + 1)); done
[ -e /kms_ready ] || { echo "[g2] kms not ready after ${n}s"; exit 1; }
echo "[g2] kms ready: $(cat /kms_ready)"
mount -t debugfs debugfs /sys/kernel/debug 2>/dev/null
D=/sys/kernel/debug/dri/0
[ -d $D ] || D=$(ls -d /sys/kernel/debug/dri/0000:* 2>/dev/null | head -1)
P=/sys/bus/pci/devices/0000:00:02.0/power
dbg() { for f in "$@"; do echo "[g2] ==== $f"; cat $D/$f 2>&1 | grep -v "^  \|Use count\|^PW_\|^DC_off\|^AUX\|^DDI\|^always\|^TC_" | sed 's/^/[g2] /'; done; }
rpm() { echo "[g2] rpm $1: status=$(cat $P/runtime_status) suspended_ms=$(cat $P/runtime_suspended_time) active_ms=$(cat $P/runtime_active_time)"; }
dc() { grep "count" $D/i915_dmc_info | tr '\n' ' ' | sed "s/^/[g2] dc $1: /"; echo; }
psr() { echo "[g2] psr $1: $(grep -h 'status:' $D/i915_edp_psr_status 2>&1 | head -1)"; }
dmesg -n 1
rpm start; dbg i915_dmc_info i915_edp_psr_status i915_pri_wm_latency
dc t0; sleep 2; dc t2; psr idle
echo "[g2] --- release the display (kill kms probe) -> fbcon"
kill $KMS_PID 2>/dev/null; sleep 2
psr fbcon; dc fbcon
echo "[g2] --- console writes (frontbuffer invalidate/flush)"
for i in 1 2 3 4 5 6 7 8; do printf 'g2 frontbuffer write %s\n' $i > /dev/tty1; done
psr after-writes; sleep 1; psr idle2; dc idle2
echo "[g2] --- DPMS off (fb blank) + runtime suspend"
echo 200 > $P/autosuspend_delay_ms
echo 1 > /sys/class/graphics/fb0/blank; echo "[g2] blank rc=$?"
sleep 4; rpm blanked
echo 0 > /sys/class/graphics/fb0/blank; echo "[g2] unblank rc=$?"
sleep 2; rpm unblanked
dbg i915_dmc_info i915_edp_psr_status
echo "[g2] --- second suspend/resume cycle"
echo 1 > /sys/class/graphics/fb0/blank; sleep 3; rpm blanked2
echo 0 > /sys/class/graphics/fb0/blank; sleep 2; rpm unblanked2; dc end; psr end
echo "[g2] --- restart kms probe (final image)"
rm -f /kms_ready; /bin/drm_kms_probe /dev/dri/card0 -1 &
KMS_PID=$!
n=0; while [ ! -e /kms_ready ] && [ $n -lt 30 ]; do sleep 1; n=$((n+1)); done
echo "[g2] kms again: $(cat /kms_ready 2>&1)"; sleep 1; psr final; dc final
# the strict verdict judges the display this probe holds
if [ -e /kms_ready ]; then echo "[probe] kms ready: $(cat /kms_ready) after ${n}s"; else echo "[probe] kms not ready after ${n}s"; fi
