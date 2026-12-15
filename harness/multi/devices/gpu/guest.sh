#!/bin/sh
# gpu (guest): set a mode with drm_kms_probe and hold the framebuffer for the
# rest of the boot (the i915 verdict samples the enabled plane at QEMU exit).
if [ ! -e /dev/dri/card0 ]; then
    echo "[probe] kms not ready: no /dev/dri/card0"
    exit 1
fi
/bin/drm_kms_probe /dev/dri/card0 -1 &
n=0
while [ ! -e /kms_ready ] && [ "$n" -lt 120 ]; do sleep 1; n=$((n + 1)); done
if [ -e /kms_ready ]; then
    echo "[probe] kms ready: $(cat /kms_ready) after ${n}s"
else
    echo "[probe] kms not ready after ${n}s"
    exit 1
fi
