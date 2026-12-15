#!/bin/sh
# ahci (guest): find the disk carrying the host's signature, write ours at 4096.
SIG="FSC-MULTI-AHCI-R-0001"; WSIG="FSC-MULTI-AHCI-W-0001"
n=0; dev=
while [ -z "$dev" ] && [ $n -lt 30 ]; do
    for b in /dev/sd?; do
        [ -b "$b" ] || continue
        [ "$(dd if=$b bs=512 count=1 2>/dev/null | head -c ${#SIG})" = "$SIG" ] && dev=$b
    done
    [ -n "$dev" ] || { sleep 1; n=$((n + 1)); }
done
[ -n "$dev" ] || { echo "MULTI-BLK FAIL no disk with the signature after ${n}s ($(ls /dev/sd* 2>/dev/null))"; exit 1; }
echo "MULTI-BLK read OK ($SIG on $dev)"
printf '%s' "$WSIG" | dd of=$dev bs=4096 seek=1 conv=notrunc,fsync 2>/dev/null
sync
echo "MULTI-BLK write done"
