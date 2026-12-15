# Track V (storage) handoff

## What V owns
- `os/bdev.fs`: block layer.
  - REQ msg protocol: OP/UNIT/LBA/CNT/BUF/BOFF/REPLY/STATUS (8×i64), with buf handle + offset.
  - Device and partition registry; GPT/MBR/raw-FAT32 scan; 512e emulation.
  - Shared MSI/MSI-X ISR stub, which wakes with lock cmpxchg SLEEPING→READY.
  - Legacy 4-ring blk adapter (`bdevLegacyCtl`/`bdevLegacyProc`), to be deleted after U4.
  - Write gate: writes are allowed only to GPT partitions named FSCTEST-* and, after V5, FSCVM-*.
- `os/nvme.fs`: NVMe driver.
  - CAP.TO reset, admin and I/O queues, PRP lists.
  - MSI-X with a polling fallback; multiple controllers and namespaces; TSC timeouts.
- `os/ahci.fs`: AHCI driver.
  - HBA reset, IDENTIFY, READ/WRITE DMA EXT, FLUSH, MSI.
  - Every wait is time-bounded.
- `os/storage.fs`: storage manager proc.
  - Scans disks; reads the ESP boot image.
  - FAT32 reader/writer (multi-proc safe, fsck-clean).
  - Self-tests: FAT workers, raw stress, JFS+VFS on FSCTEST-JFS.
- `scripts/storage/*`: QEMU oracle test.
  - `test_storage.sh` (the claimed test), `run_qemu.sh`, `mkimg.sh`, `gptmake.py`.
  - `verify.py` checks: host files read by the OS; OS-written files read back by mtools; `fsck.fat -n`; protected regions unchanged.
- `os/files.txt` + `scripts/os_files.sh` + `scripts/check_os_files.sh`: the single OS source list (set V).
- kernel.fs hook: `let _ = storageInit ()` before "// --- Boot APs ---" (approved by L).

## Landed
- **V/1214-224653-3296701:** os/files.txt as the single source of truth, plus consumers.
- **V2/1214-231142-3732167:** bdev, nvme, ahci, storage, scripts/storage, files.txt entries, kernel hook.
  - Later partially REVERTED by J3b/1215-004644-548803: its stale overlay deleted the files.txt entries and the hook.
  - On baseline d4a6c70f / bb5b6789 the storage stack is **not compiled**. V3 restores it.

## Pending (wave queue)
- **V3/1215-020347-1389550** (urgent, no --after; base d4a6c70f).
  - Restores V2's files.txt entries and the kernel hook.
  - Fixes the MSI ack races: NVMe re-reaps after every CQ doorbell write; AHCI does a second port pass after acks.
  - Claim: `bash scripts/storage/test_storage.sh`. Selftest PASS.
- **V4/1215-021234-1459109** --after M2,V3.
  - Lost-interrupt watchdog in NVMe and AHCI (I's pattern): only the IRQ wake reaps; a 100 ms deadline tick; two ticks of visible work with no ISR count change counts as lost.
  - Prints `[STOR] lost-interrupts=N`; verify.py fails on N > 0.
  - Fault knob: fw_cfg `opt/fsc/stor_fault=1` drops the 20th IRQ. With it on, both NVMe and AHCI give lost=1 and FAIL with I/O recovered, which proves the gate catches it.
  - bdevComplete replies only to a live ring owner (M2's `ringOwnerAlive`); otherwise it frees the request.
  - Claim: test_storage.sh. Selftest PASS.
  - Matrix on f1ec+M2+V3+V4: q35-nvme-smp4, q35-ahci-smp4, pc-nvme, pc-ahci all PASS with lost=0.
  - Status conflict: LU/1215-032842 conflicts with V4, J2c and U4 on os/blk.fs. V4 itself doesn't touch blk.fs, so the conflict is between LU and the others.
- **Related sets by other tracks:**
  - M2/1215-015142-1221337 (ringOwnerAlive).
  - U4/1215-031741-1983637 (M: SCSI/USB serve the bdev REQ protocol; the legacy adapter is unused afterwards). Chained --after M2,V3,V4.

## Unsubmitted work → handoff/V/overlay (see overlay/NOTES.txt)
- **V5:** writable VM disks for H's VMM.
  - GPT name prefix "FSCVM-" → PART_VM, writable.
  - `partFindName "FSCVM-x"`, plus the `partScanDone` ready flag.
  - FSCVM-selftest partition in test images; verify checks it's registered and untouched.
  - Selftest PASS (--after V4) on d4a6c70f. Not submitted.
  - H's blk backend is to chain --after V5.
- **fwsvc (firmware service):** os/fwsvc.fs plus hook, files.txt entry, doc row, and test harness changes. **Written, never compiled or run.**

## API agreements (keep them)
- **fwsvc, agreed with J3, WF and BT:**
  - `fwClientOpen ()` once per proc; `fwLoad reply "vendor/name.bin" timeoutUs`.
  - Returns a buf the client owns (bufLen = size, bufRelease when done) or a negative status:
    - ENOENT -2
    - ENOESP -19
    - EINVAL -22
    - ETOOBIG -27 (>2 MiB)
    - ETIMEDOUT -110
    - EIO -5
    - ENOMEM -12
  - Names are relative to ESP:/firmware/, matched LFN case-insensitive; allowed chars are `[A-Za-z0-9._+-/]`; no `..`; at most 128 bytes.
  - Kinds 0x0F01 (FwReq) and 0x0F80 (FwResp); range 0x0F00-0x0FFF claimed for V (0x0E is WF).
  - Reads FAT32 volumes on NVMe and AHCI only: GPT ESP, then MBR FAT32, then whole-disk FAT32.
  - Harness disks must be FAT32 on AHCI or NVMe (e.g. `file=fat:32:rw:DIR` on ICH9 AHCI). Plain `fat:rw:` on pc is PIIX IDE + FAT16, which is unsupported.
  - J3 attaches its own fat:32 disk on AHCI.
  - Files clients will request:
    - J3: i915/*guc*, *huc*.
    - WF: intel/iwlwifi/iwlwifi-so-a0-gf-a0-89.ucode, .pnvm; mediatek/WIFI_MT7922_patch_mcu_1_1_hdr.bin, WIFI_RAM_CODE_MT7922_1.bin.
    - BT: intel/ibt-0040-0041.sfi/.ddc; mediatek/BT_RAM_CODE_MT7922_1_1_hdr.bin.
    - All are under 2 MiB.
  - When M3 lands, switch the reply buf to bufGiveTo/bufTake inside fwLoad; the client API is unchanged.
- **H (VMM virtio-blk):**
  - GPT partition "FSCVM-<name>" on a 512 B-LBA QEMU NVMe drive (cache=writeback).
  - Wait for `partScanDone`, then `partFindName` + `bdevOpen` from the proc that will do the I/O; use one handle per worker.
  - Advertise BLK_SIZE = hBs h. FLUSH maps to BDEV_FLUSH (a real NVMe Flush / ATA FLUSH CACHE EXT). FUA = write + flush.
- **E (recorder):** may add `storageInitOut out`, which hands the JFS vReq/vResp to a launcher ring. In E's own set, chained --after V5 and U4. It must replace, not duplicate, the storageInit line.

## Open bugs / known issues
- **Ring-3 quantum starvation:** the ring-3 isolated proc's quantum (umTimerQuantum) starves native procs under smp1. FAT workers take ~80 s on smp1 versus ~2 s on smp4. Reported to L; not V's code.
- **Per-proc globals:** when K's per-proc-globals flip lands, V's module-level mutables become per-proc. These need `[<Shared>]` (scalars) or a move into pages: partTab, partCount, partNames, partScanDone, bdevTab/bdevCount, nvmeCtrls/ahciHbas arrays, fwRing.
  - The arrays (nvmeCtrls, ahciHbas) are GC objects and are NOT allowed as shared; convert them to page tables.
- **fsc output nondeterminism** (K): ~370 bytes differ between identical builds. check_os_files.sh tolerates it.
- **AHCI:** one command per port (no NCQ); extra handles don't add throughput.
- **512e on 4Kn:** unaligned writes use read-modify-write through the handle bounce buffer, which is not atomic across handles. Clients should align.
- **ESP visibility:** an ESP on PIIX IDE, virtio-blk, SCSI or USB is invisible to storage/fwsvc (U4 makes SCSI/USB speak REQ, but storageScanAll scans only NVMe/AHCI kinds).

## Next steps, in order
1. Watch V3 and V4 land. If V3 is rejected again, check that no other set deleted the files.txt entries or the hook (J3b did it before).
2. Submit **V5** from handoff/V/v5-overlay (`w rebase` first):
   `w submit V5 <ovl> --after V4 --test 'bash scripts/storage/test_storage.sh'`.
   Tell H the set id.
3. **fwsvc:**
   - Build the overlay on baseline+M2+V3+V4+V5+Kdoc and fix compile errors. Watch for fsc quirks: no while-loops inside if-branches; keep functions small.
   - Run test_storage.sh: it must show `[FW] known file size=307277 crc=...` matching the host file, and `[FW] self-test PASS` (absent → -2, `../` → -22).
   - Also test a disk with no firmware dir (SKIP line) and a run with no disks (ENOESP).
   - Submit `--after V5,Kdoc`, then send the set id to J3, WF and BT.
4. **bdev cleanup after U4 lands:**
   - Delete bdevLegacyCtl and bdevLegacyProc (nothing calls them after U4).
   - Then convert buf sites to M3's bufTake/bufShare/bufGiveTo when M3 lands, and call bufCapStrict() in the V procs.
5. Per-proc globals migration (see open issues) together with M's OS migration set.
6. Optional:
   - NCQ for AHCI.
   - More NVMe I/O queues (per-CPU).
   - An address-list zero-copy op for H.
   - PIIX IDE, if harnesses keep pc + `fat:rw`.

## External inputs
- None. All tests use QEMU NVMe/AHCI with images generated by scripts/storage/mkimg.sh (mtools, mkfs.fat, fsck.fat, python3).

## Files in handoff/V/
- `overlay/`: V5 + fwsvc, unsubmitted (NOTES.txt explains).
- `v5-overlay/`: V5 alone.
- `scratch/`: my dev scripts.
  - build.sh, run.sh, matrix.sh: they hard-code scratch paths; matrix configs include smp4 and fault-knob runs.
  - tfcatch.sh: catches triple faults via `-no-shutdown` + `info registers`.
  - tools/: mkimg/gptmake/verify/mon.py.
  - repro/: fsc bug repros (op_name_collision.fsx and r3.fsx).
