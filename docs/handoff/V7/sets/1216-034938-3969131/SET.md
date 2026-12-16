# Wave set V7/1216-034938-3969131

- status: PENDING (queued); never gated
- submitted: 2026-12-16 03:49:38
- base baseline: ed3aa7b417c35102
- --after: V5 Kdoc
- files: 7 changed

## Description

V7 (track V, after V5 + Kdoc): firmware service. New os/fwsvc.fs (after storage.fs) + kernel.fs 'let _ = fwsvcInit ()' after storageInit. One proc serves ESP:/firmware/<path> to bufs over rings, for J3 (GuC/HuC/DMC), WF and BT (agreed API). Client: fwClientOpen () (per-proc reply ring), fwLoad reply name timeoutUs -> buf handle (bufLen = size; caller releases) or a negative status: ENOENT -2, EIO -5, ENOMEM -12, ENOESP -19, EINVAL -22, ETOOBIG -27 (>2 MiB), ETIMEDOUT -110; stale replies after a timeout are dropped. Names: relative, '/'-separated, <=8 levels, components <=100 chars, no '.', '..' or empty parts; lookup is case-insensitive with VFAT long names (LFN checksum checked) and 8.3 fallback. Volumes: every ESP, then MBR FAT, then raw-FAT partitions (up to 8), after storage's partScanDone. Messages: K's 8-byte header, kinds 0x0F01 FwReq / 0x0F80 FwResp; docs/globals-design.md registers range 0x0F00-0x0FFF for V (0x0F10.. reserved for the bdev REQ protocol). Writers serialised by a lock (SPSC rings); replies only to a live ring owner (ringOwnerAlive). Self-test proc ([FW] self-test PASS/FAIL/SKIP): mixed-case LFN file firmware/fsc-test/Known-Firmware_Long.Name.bin (300 KiB+77, seed 4242, added to the test ESP by mkimg.sh) requested in lower case must match size + CRC32 (verify.py checks against the host file), absent name -> -2, '..' -> -22. run_qemu.sh STOP waits for both [STOR] DONE and the [FW] verdict. Note: only FAT32 on NVMe/AHCI; QEMU's fat:rw: vvfat is FAT16 on PIIX IDE (not driven), so test disks use fat:32 on AHCI/NVMe. selftest PASS selftest-V7-1216-033809.

## Claims (tests)

    bash scripts/storage/test_storage.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
