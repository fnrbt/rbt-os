# Wave set U4/1215-212644-2719238

- status: PENDING (queued); never gated
- submitted: 2026-12-15 21:26:44
- base baseline: 6165b0b6d9453c4d
- --after: V3
- files: 7 changed

## Description

U4 (track M, agreed with V): SCSI (virtio-scsi) and USB mass-storage block drivers serve V's bdev request protocol; the legacy 4-ring single-sector protocol is gone. os/blk.fs: scsiBlkProc / usbBlkProc register as BDEV_SCSI=4 / BDEV_USB=5 (BDEV_VIRTIO=3 reserved), add a whole-disk partition and announce it (index+1) on a boot handshake ring; they serve REQ msgs (READ/WRITE/FLUSH, bounds-checked, buf retained while the DMA runs via bdevAccept/bdevComplete, positive status = sense key 4 when the transport has no sense data), maxBlk = 2 MiB / block size. fat32Proc / jfsProc take that ring and use bdevOpen handles (bdevRead512/Write512); jfs file reads DMA whole sectors straight into the FS_READ buf (bdevRead512N, still zero-copy). storage.fs: storageStartJfs starts jfsProc on the partition directly (REMOVES V: the bdevLegacyProc spawn and its pid print `putd p1` in storageStartJfs; V deletes bdevLegacyCtl/Proc after this lands); storageScanAll scans only NVMe/AHCI kinds (SCSI/USB disks belong to the kernel's FS stacks). bdev.fs: bdevRegister/partAdd serialised by procSpawnLock (drivers register from any CPU). fat32.fs: FSInfo free count/next-free set to unknown after cluster allocation (fsck.fat flagged the stale count; pre-existing). New claimed test scripts/blkfs_check.sh: q35 + virtio-scsi FAT32 disk + xHCI usb-storage disk: SCSI HELLO.TXT read, WORLD.TXT written and read back, JFS/VFS test on USB reads back, host mtype sees WORLD.TXT, fsck.fat clean, both drivers registered; smp1 and smp4. Rebased for wave 8 onto V3 only (no longer after M2/V4).

## Claims (tests)

    bash scripts/blkfs_check.sh
    BFC_SMP=4 bash scripts/blkfs_check.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
