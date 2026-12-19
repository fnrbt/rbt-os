#!/bin/busybox sh
# Sector 8 and the following per-boot records are outside the block probe
# (sector 0) and soak ranges (sector 512 onwards). Boots are numbered 1..99.
marker() {
  printf '%s\n' "$1" >/tmp/disk-marker &&
    dd if=/tmp/disk-marker of=/tmp/disk-sector bs=512 count=1 conv=sync status=none
}

write_sector() {
  dd if=/tmp/disk-sector of=/dev/vda bs=512 seek="$1" count=1 oflag=direct conv=notrunc,fsync status=none
}

check_sector() {
  dd if=/dev/vda of=/tmp/disk-read bs=512 skip="$1" count=1 iflag=direct status=none &&
    cmp -s /tmp/disk-sector /tmp/disk-read
}

boot=$1
case "${2:-}" in
  OFFLINE)
    # On the BSP, verify the last boot's write before committing this boot's.
    if [ "$boot" -gt 1 ]; then
      marker "fsc-hotplug boot=$((boot - 1))" && check_sector "$((8 + boot - 1))" || exit 1
    fi
    marker "fsc-hotplug boot=$boot" && write_sector "$((8 + boot))"
    exit $? ;;
  ONLINE)
    # The restarted AP must see the BSP's flushed record via direct I/O.
    marker "fsc-hotplug boot=$boot" && check_sector "$((8 + boot))"
    exit $? ;;
esac

marker fsc-persistent-disk-regression || exit 1
if [ "$boot" = 1 ]; then
  write_sector 8 || { echo HV-DISK-WRITE-FAIL; exit 1; }
  echo HV-DISK-WRITTEN
else
  check_sector 8 || { echo HV-DISK-PERSIST-FAIL; exit 1; }
  echo HV-DISK-PERSIST-OK
fi
