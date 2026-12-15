#!/bin/sh
# nvme (guest): read the host's signature from LBA 0, write ours at 4096.
SIG="FSC-MULTI-NVME-R-0001"; WSIG="FSC-MULTI-NVME-W-0001"
n=0; while [ ! -b /dev/nvme0n1 ] && [ $n -lt 30 ]; do sleep 1; n=$((n + 1)); done
[ -b /dev/nvme0n1 ] || { echo "MULTI-BLK FAIL no /dev/nvme0n1 after ${n}s"; exit 1; }
got=$(dd if=/dev/nvme0n1 bs=512 count=1 2>/dev/null | head -c ${#SIG})
[ "$got" = "$SIG" ] || { echo "MULTI-BLK FAIL read sig '$got'"; exit 1; }
echo "MULTI-BLK read OK ($SIG)"
printf '%s' "$WSIG" | dd of=/dev/nvme0n1 bs=4096 seek=1 conv=notrunc,fsync 2>/dev/null
sync
echo "MULTI-BLK write done"
