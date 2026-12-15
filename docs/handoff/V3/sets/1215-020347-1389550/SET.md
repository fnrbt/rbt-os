# Wave set V3/1215-020347-1389550

- status: PENDING (queued); never gated
- submitted: 2026-12-15 02:03:47
- base baseline: c8747ce786037d98
- --after: (none)
- files: 4 changed

## Description

Track V: (1) restore V2's os/files.txt entries (bdev/nvme/ahci after xhci, storage after vfs) and the kernel.fs storageInit hook, both reverted by J3b's stale overlay in wave 1215-005724 (storage stack was not compiled; caused V3's earlier claim failure). (2) edge-triggered MSI ack races: NVMe re-reaps after every CQ-head doorbell write until phase says empty; AHCI second port pass after acks re-reads PxCI/PxIS.

## Claims (tests)

    bash scripts/storage/test_storage.sh

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
