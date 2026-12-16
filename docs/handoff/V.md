# Track V (storage) handoff -- 2026-12-16 wind-down

## What V owns
- `os/bdev.fs`: block layer.
  - REQ msg protocol: OP/UNIT/LBA/CNT/BUF/BOFF/REPLY/STATUS, carrying a buf handle plus an offset.
  - Device and partition registry; GPT/MBR/raw-FAT32 scan; 512e emulation.
  - Shared MSI/MSI-X ISR stub.
  - Write gate: writes go only to GPT partitions named FSCTEST-* and FSCVM-* (FSCVM-* after V5).
  - Legacy 4-ring adapter `bdevLegacyCtl`/`bdevLegacyProc`: delete after U4.
- `os/nvme.fs`, `os/ahci.fs`: the NVMe and AHCI drivers.
- `os/storage.fs`: storage manager.
  - FAT32 r/w, fsck-clean.
  - Self-tests: FAT workers, raw stress, JFS+VFS on FSCTEST-JFS.
- `os/fwsvc.fs` (V7) and `os/fwclient.fs` (V7b): the firmware service for J3, WF and BT. The agreed API is below.
- Since 12-16, int32-port ownership of the storage stack:
  - jfs, vfs, fat32, scsi, blk (blk only after U4);
  - virtio.fs core, coordinated with N2 (net) and J (gpu_virtio);
  - nvme, ahci, bdev, storage, fwsvc, fwclient.
- `os/pci_enum.fs` (V6): the boot PCI table plus the find API for all buses.
- `scripts/storage/*`:
  - `test_storage.sh`: the main claim.
  - `test_vscsi.sh`: the virtio-scsi oracle, new in V10.
  - `run_qemu.sh`, `mkimg.sh`, `gptmake.py`, `verify.py`.
  - `os/files.txt` is the single OS source list.

## Landed
- No V set landed on 12-16.
- Earlier landings: V/1214-224653, and V2/1214-231142, which was partly reverted by J3b. V3 restores it.

## Pending sets (R exports these to docs/handoff/V/sets/)
| set | after | claims | state |
|---|---|---|---|
| V3/1216-102022-1660170 | - | test_storage.sh | Fresh selftest PASS 12-16 (selftest-V3-1216-084559). Restores the files.txt storage entries and the kernel storageInit hook, plus the NVMe/AHCI MSI re-reap fix. **Master does not compile the storage stack without it.** |
| V4/1216-102300-1708973 | M2,V3 | test_storage.sh | Fresh selftest PASS (selftest-V4-1216-084847). Lost-interrupt watchdog; `[STOR] lost-interrupts=N`. Desc says REMOVES V3: the reap loop moved into a helper. |
| V5/1215-212214-2661031 | V4 | test_storage.sh | Writable FSCVM-* VM disks for H; partFindName; partScanDone. Base 30 h old; may need rebase plus a fresh selftest. |
| V7/1216-034938-3969131 | V5,Kdoc | test_storage.sh | fwsvc: ESP:/firmware/<path> to bufs over rings. |
| V7b/1216-060932-3133688 | V7 | test_storage.sh | fwclient.fs split, placed early in files.txt (after proc.fs). |
| V9/1216-043549-529935 | - | test_storage.sh q35-nvme | test_storage.sh: no EFI fallback. |
| V6a/1216-040850-64510 | P,V6 | harness/acpi/os_test.sh q35 pc; scripts/test_os_pci_bridge.sh | acpi_svc.fs uses pci_enum. **Its dependency V6 was rejected.** |
| V10/1216-101005-1196937 | RC.4,V6,RB7.2,U4 | test_vscsi.sh pc q35 | virtio.fs int32 port (typed KPtr/DmaAddr/MmioBase) plus kernel.fs `vqCtxInit ()`. Selftest PASS (selftest-V10-1216-082657). **Depends on the rejected V6.** RB8 chains its kernel.fs port after V10. |

## REJECTED and not pending: V6
- V6/1216-043551-530184 was rejected in wave 1216-111229 as "unattributable together".
- The group verdict was claim:N2:3, claim:RB3:0, claim:RB7.6:0, host-paths; 20 sets were rejected together. V6 itself had a selftest PASS.
- Its diff and meta are saved in handoff/V/overlay/V6-rejected/. **Resubmit it first:** V6a, V10, V11, V13 and V8 all chain on it.

## Unsubmitted work: handoff/V/overlay/ (details in NOTES.txt)
- **V6-rejected/:** resubmit as V6.
- **V11/:** scsi.fs int32 port.
  - Built, not tested.
  - After V10; claim test_vscsi.sh pc q35.
  - Also holds a better test_vscsi.sh with failure diagnostics.
- **V13/:** rt_str string sites in bdev, storage and fat32.
  - Built, not tested.
  - After RB7.7,U4,E,V6,V10.
  - Claims: test_storage q35-nvme q35-rawfat q35-jfs, and test_vscsi pc q35.
- **V8/:** bdevSyncFor delegates to RC.3 syncUntil.
  - smp4 FAIL, open bug below.
- **V12-draft/:** partial bdev int32 port.
  - On hold: it uses local helpers, which is forbidden. Reference only.

## Open bugs
1. **V8, q35-nvme-smp4 gives "no [STOR] DONE" with the syncUntil-based bdevSyncFor.**
   - Same selftest: q35-nvme and pc-ahci PASS.
   - The older V8 (bdev's own copy of the sleep path) passed smp4.
   - The only behavioural difference is that `sync` (inside syncUntil) runs `procSafePoint ()`, a GC idle collect, before every block. The NVMe poll loop calls bdevSyncFor on every pollUs tick, so it now GCs at each poll on SMP.
   - Suspects:
     - a raw heap pointer held across the poll in nvme/bdev;
     - GC cost under smp4 pushing the run past the test timeout.
   - No serial log: the selftest's "kept" tree was empty (a w bug, reported in my last report).
   - Next: boot q35-nvme-smp4 with V8 versus the baseline (scratch/v8inv.sh does exactly this) and read the serial log.
   - If it is GC at every poll: use trySync plus a deadline loop for short polls, or ask RC for a syncUntil variant that skips the safe point. Do NOT copy proc internals into bdev again.
2. **Fixed by U4, not by V: master's fat32Proc (the virtio-scsi FAT path) never updates FSInfo.**
   - After it writes WORLD.TXT, `fsck.fat -n` exits 1 ("Free cluster summary wrong").
   - U4's fat32.fs adds fat32FsInfoInvalidate. That is why V10 chains --after U4.
   - Reproduced on the host by writing a cluster, FAT entry and dirent without touching FSInfo.
3. **Vector collision.** bdevIrqAlloc's pool 0x60-0x7F overlaps WF's iwl 0x78 and mt 0x79.
   - RB8.vec/1216-094556 adds dev.fs vectorAlloc plus the lyrVectorReserved table, which lists V's pool with V as owner.
   - When bdev moves to vectorAlloc/irqWaitAlloc, delete that reserved line.
4. Still true from 12-15:
   - Ring-3 quantum starvation of native procs on smp1 (L).
   - Per-proc-globals: V's module mutables need [<Shared>] or a move into pages.
   - AHCI has no NCQ.
   - 512e RMW is not atomic across handles.
   - storageScanAll scans only NVMe/AHCI kinds.

## Next steps, in order
1. Resubmit V6 from overlay/V6-rejected (rebase, `w selftest V6 ...`, then `w submit`, same claims).
2. Watch V3, then V4, then V5, V7, V7b land. V5 has a 30 h-old base: rebase it and run a fresh selftest if R or the gate asks.
3. Make sure V10 (after V6) lands, then submit V11 (selftest first) and V13 (both claims).
4. Fix V8 (open bug 1) and submit it --after RC.3,U4,V6.
5. Port the storage stack onto **layer v1**, which landed 12-16: RC.13 units, RC.15 time, RC.16 hw, RC.19 dev, RC.20, plus RB7.9 rt.fs and RB7.7 rt_str.
   - Order: bdev, nvme, ahci, storage, fwsvc, fwclient; then fat32, jfs, vfs; then blk (after U4).
   - Redo virtio.fs and scsi.fs on the layer per RB6's checklist:
     - modern virtio-pci only; drop the legacy 0x1001 I/O-port path (virtioBlkFind/virtioBlkInitQueue);
     - replace raw ptrRead/Write, portIn/Out, structAt, cpuMfence and cpuPause with layer calls;
     - RB6 is building a host modern virtio-blk model, so use tools/hostbuild/meter.sh to get a VM-free host test.
6. After U4: delete bdevLegacyCtl/Proc. After M3: convert bufs to bufTake/bufShare/bufGiveTo plus bufCapStrict.

## Rulings to keep (from main / RC / the user)
- **Port DONE** means all of:
  - hw lint 0;
  - no certain/likely rows in `--int32-report`;
  - register blocks, DMA and time go through the layer;
  - no runtime knowledge outside rt.fs/stubs.fs;
  - F# units on every dimensioned number.
- "An int->int64 widening alone is rejected in review."
- Do NOT invent local helpers; missing layer API goes to RC.
- User principles: (1) abstract hardware details, (2) assume no compiler/runtime knowledge, (3) use F# units.
- **Architecture:**
  - Procs interact only through ring messages and refcounted bufs; no cross-proc closures.
  - ISRs only set a WaitFlag or wake a waiter.
  - No proc-heap pointers in module mutables.
  - GC heaps hold data structures only; bulk data lives in bufs.
- **rbt freeze:** no new fsc intrinsics or prelude changes, no proc/GC/ctx model changes, no new fake-closure stubs.
- **Tests:**
  - Never fall back to another EFI.
  - Print `EFI: <path> sha256=<16> built=<mtime>`.
  - `w submit` needs a PASSing `w selftest` of the same set; never use --untested.
  - Replacing a pending set needs `--replace`.
  - Removing other tracks' lines needs `REMOVES <track>:<why>` in the desc.
- **Process:**
  - Never use /tmp; never use DISPLAY=:1.
  - No direct shared-tree edits; no git state changes.
  - Don't edit os/gpu_*.fs, gfx.fs or font.fs.
  - Kill only by PID, only your own processes.
  - At most 3 queued b slot commands per track.

## Agreed APIs (unchanged)
- **fwsvc** (J3/WF/BT):
  - `fwClientOpen ()`, then `fwLoad reply "vendor/name.bin" timeoutUs`. Returns a buf, or ENOENT -2 / ENOESP -19 / EINVAL -22 / ETOOBIG -27 (>2 MiB) / ETIMEDOUT -110 / EIO -5 / ENOMEM -12.
  - Names are under ESP:/firmware/.
  - Kinds 0x0F01/0x0F80; V owns 0x0F00-0x0FFF.
  - Only FAT32 on NVMe or AHCI is supported.
- **H VMM:**
  - Uses GPT "FSCVM-<name>" partitions; waits for partScanDone, then partFindName + bdevOpen.
  - FLUSH maps to BDEV_FLUSH.
- **RB8:** chains its kernel.fs port --after V10. V10 keeps these int wrappers until their callers port: vqCtxGet/Set, vqSetDesc(Chain), virtioBlkRead, virtioPciFindCfg, virtioModernInit*, vqInitQueueModern, vqNotifyModern, bgaFbAddr.

## Tools (handoff/V/scratch/)
- `chaintree.py DEST TRACK[,..]`: materializes the shared tree plus those pending sets and their --after chains, the way w selftest composes them. Good for diffing and building patches against the chain.
- `bld.sh TREE OUT.efi`: OS compile through `b slot --pe`.
- `rep.sh TREE FILES`: K's `--int32-report` compiler (trackK/int32rep-fsc/fsc.dll) run on a tree.
- `rep-ct1.tsv`: the int32 report before the port. Certain+likely rows per file:
  - jfs 548, bdev 283, vfs 169, storage 162, nvme 137, fwsvc 135, fat32 133, ahci 183, fwclient 43, blk 34;
  - virtio and scsi are clean after V10/V11.
- `chainV.sh`, `chainV4.sh`: selftest-then-submit chains (examples). `v8inv.sh`: the V8 smp4 A/B check.
- `*.desc`: descriptions of V3, V4 and V10.
- Older dev scripts: build.sh, run.sh, matrix.sh, tfcatch.sh, tools/, repro/.

## External inputs
- None. Tests use QEMU NVMe/AHCI/virtio-scsi and images made with mkfs.fat/mtools/fsck.fat/python3 (scripts/storage/mkimg.sh).
