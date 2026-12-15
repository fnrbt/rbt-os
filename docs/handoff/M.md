# Track M (OS process model: per-proc small GC heaps, out-of-heap ref-counted bufs, IPC)

## Owns
- os/ipc.fs (bufs: pool, BufRef/cleaners, capabilities; rings), os/proc.fs (spawn/exit/reap, per-proc GC heap
  sizing+growth+pause stats, sync/yield, ringSendBuf/ringRecvBuf/bufGive/bufShare), os/mbench.fs (benchmark/proof
  procs), scripts/mbench_check.sh, scripts/smp_yield_stress.sh, scripts/bufcap_audit.sh (M3),
  os/blk.fs (SCSI/USB block drivers since U4), the fat32/jfs bdev-client glue (U4).
- Design doc: handoff/M/BUFS.md (buf API, ownership rules, adoption notes; record-typeId note until compiler K4).
  Original audit brief: handoff/M/BRIEF.md; adoption notes: handoff/M/notes_adoption.txt.

## Landed
- Earlier M sets (wave 1 / M) landed before baseline d4a6c70 (see `w log`).

## Pending (in the wave queue; R exports them)
- M2/1215-015142-1221337  --after M; base c8747ce. Process-model GC pause stats/growth, BufRef single
  construction site (bufRefMake: fsc gives each record construction site its own typeId), ringOwnerAlive/xheap,
  smp yield. Claims: scripts/mbench_check.sh (MBC PASS: churn 72/72 LEAKS=0, zero-copy copied=0, boundary
  live 1136 vs 9344 / gctime 32.9M vs 64.7M ticks), scripts/smp_yield_stress.sh (70000 yields, 3 CPUs). Selftest PASS.
- U4/1215-031741-1983637  --after V3,V4 (V3/V4 are --after M2). SCSI+USB block drivers serve V's bdev REQ
  protocol; legacy 4-ring protocol removed; fat32/jfs use bdevOpen handles; FSInfo invalidate fixes fsck.
  REMOVES V: bdevLegacyProc spawn in storageStartJfs. Claims: scripts/blkfs_check.sh smp1 + smp4 (selftest PASS).
  After it lands V may delete bdevLegacyCtl/bdevLegacyProc. Desc text: handoff/M/U4-desc.txt.

## Unsubmitted: M3 (handoff/M/overlay/, see its NOTES.txt). Compiles? unknown (one error fixed, rebuild not run).
Contents:
1. Buf capabilities (coordinator directive): handles = (gen<<12)|idx with a random 19-bit gen (xorshift seeded by
   rdtsc), bufMax 4096. Per-reference holder records (bufHTab, 16384 x 32 B: next, bufIdx, serial, held, pending,
   strict, pid). Identity = spawn serial (bufMe(); 0 = kernel/AP). API: bufGiveTo h ser / bufShareTo h ser,
   bufGive h pid / bufShare h pid (proc.fs), bufTake h, bufReclaim, ringSetReader rb + ringSendBuf rb h /
   ringRecvBuf rb (ring stores reader serial+1 at 32+cap*4; rings are 40+cap*4 bytes). bufAddr/bufAt/bufSetLen/
   bufMetaSet/retain/release check bufCanUse. Modes: bufCapMode 1 = audit (default: violation = logged implicit
   transfer), 2 = enforce. Per proc: bufCapStrict() (ctx+2632 = 1) -> its violations are denied and logged
   "[BUFCAP] STRICT"; bufCapEnforceTest (=2) for tests. ctx offsets gstCapStrict 584/Implicit 592/Denied 600
   (gstBase 2048). Exit sweep (bufCapSweep serial in procReapSlot) drops pending grants. Reports: bufStatsPrint
   "[BUFCAP] mode= implicit= denied= strict= bearer= swept= holders= holder-fails= sg-bufs= sg-cross=" and
   bufCapReport() per pid. mbench phase 10 tests forged/stale handles, give+take, untaken-grant sweep.
2. Large bufs (coordinator + J3/E/H requests): bufOrders 13 (16 MiB contiguous runs), pool cache bounded by
   bufKeepFor (orders > 5 keep 2048>>o runs). Above 16 MiB or when no run: scatter list of 2 MiB chunks behind one
   handle (entry +0 = list page, +56 = chunk count, +60 = pages), max 512 chunks = 1 GiB. Accessors: bufChunks,
   bufChunkAddr, bufChunkBytes, bufIsContig, bufPageAddr, bufSpan. bufAddr = 0 for scatter bufs (counted);
   bufAt works within a chunk; bufCopy/bufFill/bufMapUser are chunk-aware. mbench phase 11: 8/32/100 MiB.
3. Gate item: check_all.sh `bufcap-audit` (runs scripts/bufcap_audit.sh over the run dir; FAIL on STRICT).

## Promised to other tracks (blocked on M3 set id)
- J3 (J3d --after M3): gpu_bo single large buf mapped via bufChunks loop; GT_BO_IMPORT/GT_KERNEL_LOAD bufTake;
  gtProcMain bufCapStrict.
- H: bufOrders 13 for whole-frame surfaces; SURF_PRESENT senders give/share, receivers take.
- E (screen recorder): big frame bufs; promised M4 = VFS handle-mode write [op][mount][ino][off][len|1<<30][bufH]
  (client gives buf, VFS->JFS writes whole sectors, releases) + VFS_CONNECT op giving a client its own ring pair.
  E uses inline VFS_WRITE 16 KiB chunks on storage.fs's NVMe JFS stack meanwhile.
- Per-site conversion lists (current tree; convert = sender bufGive/bufShare or ringSendBuf, receiver
  ringSetReader + bufTake/ringRecvBuf, then bufCapStrict() at proc start):
  * V  bdev.fs:231/245 (bdevAccept retain / bdevComplete release): client should bufShare h drvPid before
       sending REQ; bdevAccept should bufTake. bdev.fs:55-57 wrappers fine.
  * J/J3 gpu_drv.fs:601-659 (surface table buf, SURF blit of client surface buf -> needs take), gpu_bo.fs (20
       sites), gt_intel.fs (19), gt_proc.fs:158-159, gfx.fs:469/490 (compositor frame bufs).
  * N2/I igc.fs:44-50,126-140 (stats buf sent on igcStRing -> ringSendBuf; RX/TX frame bufs to netdev),
       igc_test.fs; netdev/rtl8125/vnet/netsvc (not in this tree yet: N2's pending sets).
  * C  crypto.fs:35-159 (local only; probably no transfer -> just bufCapStrict).
  * vfs.fs:97-127 + jfs.fs:1425 (FS_READ buf jfs->vfs->client): M owns; convert with M4.
  * A  hda.fs (not in tree yet).

## Open bugs / notes
- fsc gives each record construction site its own typeId (fixed around via bufRefMake; K4 will fix in compiler).
- fsc codegen fragile with big functions / nested if+while (see memory); keep helpers small.

## Next steps, in order
1. Build + run M3: assemble repo os/ + overlay, `bash scripts/mbench_check.sh` (env as in NOTES.txt); fix compile
   errors; expect phase 10/11 OK and no STRICT.
2. Run blkfs_check (smp1/4) + V's test_storage.sh on top; `w selftest` then `w submit M3 ... --after M2`.
3. Send the M3 set id to J3 (J3d), J, H, E, N2, V, A with the per-site lists above.
4. Watch bufcap-audit notes; once implicit=0 everywhere, set bufCapMode default to 2 (enforce) and tell main.
5. M4: VFS handle-mode write + VFS_CONNECT (for E); convert vfs/jfs FS_READ to give/take.
6. D1: move base/ipc lock and queue arrays out of GC memory. Integrate K's $rt_globalsSeed/$rt_globalsInitRefs.
7. L's iso-proc hooks: gstIsoBlock 560 / gstExitHook 568 reserved; processExit calls hook before gcRunAllCleaners.

## External inputs
- None (QEMU q35 + OVMF from distro; no firmware, no mdai use by M).
