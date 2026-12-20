#!/bin/busybox sh
# Only packaged in the Home oracle. Refuse to write an unmarked disk.
set -eu
[ "$(cat /sys/class/net/eth0/address)" = 52:54:00:12:34:56 ]
ip link set eth0 up
ip addr add 10.0.100.2/24 dev eth0
ping -q -I eth0 -c 2 -W 2 -w 6 10.0.100.1 >/dev/null
[ "$(cat /sys/block/vda/size)" = 16384 ]
dd if=/dev/vda of=/tmp/record bs=512 skip=8 count=1 iflag=direct status=none
case $(tr -d '\000' </tmp/record) in
    'FSC-HOME 0') n=1 ;;
    'FSC-HOME 1') n=2 ;;
    *) exit 1 ;;
esac
printf 'FSC-HOME %s\n' "$n" | dd of=/tmp/next bs=512 conv=sync status=none
dd if=/tmp/next of=/dev/vda bs=512 seek=8 count=1 oflag=direct conv=notrunc,fsync status=none
echo "HV-DESKTOP-DEVICES vmnet disk=$n"
