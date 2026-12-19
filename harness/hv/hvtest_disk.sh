#!/bin/busybox sh
# Sector 8 is outside the per-boot block probe and the soak ranges.
printf 'fsc-persistent-disk-regression\n' >/tmp/disk-marker || exit 1
dd if=/tmp/disk-marker of=/tmp/disk-sector bs=512 count=1 conv=sync status=none || exit 1
if [ "$1" = 1 ]; then
  if dd if=/tmp/disk-sector of=/dev/vda bs=512 seek=8 count=1 oflag=direct conv=notrunc,fsync status=none; then
    echo HV-DISK-WRITTEN
  else
    echo HV-DISK-WRITE-FAIL
    exit 1
  fi
else
  if dd if=/dev/vda of=/tmp/disk-read bs=512 skip=8 count=1 iflag=direct status=none &&
     cmp -s /tmp/disk-sector /tmp/disk-read; then
    echo HV-DISK-PERSIST-OK
  else
    echo HV-DISK-PERSIST-FAIL
    exit 1
  fi
fi
