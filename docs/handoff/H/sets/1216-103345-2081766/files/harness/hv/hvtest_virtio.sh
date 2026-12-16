#!/bin/busybox sh
# Guest-side checks for the VMM's virtio-mmio devices (run by /init).
ls /sys/bus/virtio/devices/ 2>/dev/null | while read d; do
  echo "HV-VIRTIO $d id=$(cat /sys/bus/virtio/devices/$d/device) drv=$(basename $(readlink /sys/bus/virtio/devices/$d/driver) 2>/dev/null)"
done
if [ -b /dev/vda ]; then
  echo "HV-BLK size=$(cat /sys/block/vda/size)"
  echo "hv-blk-roundtrip-$$" > /tmp/w
  dd if=/tmp/w of=/dev/vda bs=512 count=1 conv=sync,fsync 2>/dev/null
  echo 3 > /proc/sys/vm/drop_caches
  dd if=/dev/vda bs=512 count=1 2>/dev/null | head -c 20 > /tmp/r
  if cmp -s /tmp/r /tmp/w 2>/dev/null || grep -q hv-blk-roundtrip /tmp/r; then echo HV-BLK-RW-OK; else echo HV-BLK-RW-FAIL; fi
else
  echo HV-BLK-MISSING
fi
if [ -c /dev/hvc0 ]; then echo "HVC-HELLO-FROM-GUEST" > /dev/hvc0 && echo HV-HVC-WRITE-OK; else echo HV-HVC-MISSING; fi
if [ -d /sys/class/net/eth0 ]; then
  ip link set lo up; ip link set eth0 up; ip addr add 10.0.100.2/24 dev eth0
  if ping -c 3 -W 2 10.0.100.1 > /tmp/ping 2>&1; then echo HV-PING-OK; else echo HV-PING-FAIL; cat /tmp/ping; fi
else
  echo HV-NET-MISSING
fi
