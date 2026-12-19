#!/bin/busybox sh
/bin/busybox --install -s /bin
export PATH=/bin
mount -t proc proc /proc || exit 1
mount -t sysfs sys /sys || exit 1
mount -t devtmpfs dev /dev || exit 1
while IFS= read -r module; do insmod "/modules/$module" || { echo "WAYLAND-MODULE-FAIL $module"; poweroff -f; }; done </modules/load
n=0
while [ ! -c /dev/hvc0 ]; do
    n=$((n + 1)); [ "$n" -lt 50 ] || { echo 'WAYLAND-NO-HVC0'; poweroff -f; }
    sleep 0.1
done
/wayland-guest
rc=$?
echo "WAYLAND-GUEST-EXIT $rc"
sync
poweroff -f
