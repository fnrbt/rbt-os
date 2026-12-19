#!/bin/sh
# media (guest, track G7): VAAPI H.264 encode through Intel's iHD driver on the
# emulated GPU's video engine.  Holds KMS like "gpu" (the strict i915 verdict
# samples the scanout), runs vaprobe, then every case of /etc/media_cases:
#   NAME ARGS...   ->  ffmpeg -vaapi_device /dev/dri/renderD128 ARGS... /m/NAME.h264
# Each stream goes to the console base64-encoded between
#   @@media-begin NAME / @@media-end NAME rc=N bytes=B
# and the host (check.py) judges it.
export LIBVA_DRIVERS_PATH=/lib/x86_64-linux-gnu/dri LIBVA_DRIVER_NAME=iHD
[ -e /dev/dri/card0 ] || { echo "MEDIA FAIL no /dev/dri/card0"; exit 1; }
/bin/drm_kms_probe /dev/dri/card0 -1 &
n=0
while [ ! -e /kms_ready ] && [ "$n" -lt 60 ]; do sleep 1; n=$((n + 1)); done
echo "[probe] kms ready: $(cat /kms_ready 2>/dev/null) after ${n}s"
ls -l /dev/dri
mkdir -p /m
/usr/bin/vaprobe /dev/dri/renderD128 2>&1
if [ -e /etc/media_strace ] && [ -x /bin/strace ]; then
    echo "@@media strace vaprobe"
    /bin/strace -f -e trace=openat,ioctl,mmap -X verbose /usr/bin/vaprobe /dev/dri/renderD128 2>&1 | tail -n 150
fi
echo "@@media vaprobe rc=$?"
[ -r /etc/media_cases ] || exit 0
while read -r name args; do
    case "$name" in ''|'#'*) continue ;; esac
    [ "$name" = probe ] && continue
    echo "@@media-run $name $args"
    # shellcheck disable=SC2086
    /usr/bin/ffmpeg -nostdin -hide_banner -loglevel info -vaapi_device /dev/dri/renderD128 $args -y /m/$name.h264 \
        >/m/$name.log 2>&1
    rc=$?
    tail -n 25 /m/$name.log
    b=$(wc -c </m/$name.h264 2>/dev/null || echo 0)
    echo "@@media-begin $name"
    [ -s /m/$name.h264 ] && base64 /m/$name.h264
    echo "@@media-end $name rc=$rc bytes=$b"
    rm -f /m/$name.h264
done </etc/media_cases
mount -t debugfs debugfs /sys/kernel/debug 2>/dev/null
for f in /sys/kernel/debug/dri/0/gt0/uc/huc_info /sys/kernel/debug/dri/0/gt0/uc/guc_info; do
    [ -r $f ] && { echo "[media] $f:"; head -n 12 $f; }
done
exit 0
