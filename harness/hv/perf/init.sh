#!/bin/busybox sh
/bin/busybox --install -s /bin
export PATH=/bin
mount -t proc proc /proc || exit 1
mount -t sysfs sys /sys || exit 1
mount -t devtmpfs dev /dev || exit 1
dmesg -n 1
if [ "$(grep -c '^processor' /proc/cpuinfo)" != 2 ] || [ ! -b /dev/vda ]; then
  echo 'PERF FAIL prerequisites'; poweroff -f
fi
/hv-egress-peer || echo 'PERF FAIL workload'
sync
poweroff -f
