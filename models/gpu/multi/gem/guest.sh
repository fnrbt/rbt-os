#!/bin/sh
# gem (guest): hold KMS like "gpu", then run the GEM tests.
[ -e /dev/dri/card0 ] || { echo "GEMTEST open FAIL no /dev/dri/card0"; exit 1; }
/bin/drm_kms_probe /dev/dri/card0 -1 &
n=0
while [ ! -e /kms_ready ] && [ "$n" -lt 60 ]; do sleep 1; n=$((n + 1)); done
echo "[probe] kms ready: $(cat /kms_ready 2>/dev/null) after ${n}s"
/bin/gemtest /dev/dri/card0 "$(echo ",$DEV_ARG," | sed "s/,adlp,/,/g; s/,guc=[0-9-]*,/,/g; s/^,*//; s/,*$//")"
rc=$?
mount -t debugfs debugfs /sys/kernel/debug 2>/dev/null
if [ $rc -ne 0 ] && [ -r /sys/kernel/debug/dri/0/gt0/engines ]; then
    head -c 6000 /sys/kernel/debug/dri/0/gt0/engines
fi
exit $rc
