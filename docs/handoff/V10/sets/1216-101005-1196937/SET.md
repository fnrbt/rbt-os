# Wave set V10/1216-101005-1196937

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:10:05
- base baseline: b36d3179292dca37
- --after: RC.4 V6 RB7.2 U4
- files: 3 changed

## Description

V10 (track V, int32 port of the virtio core os/virtio.fs; after RC.4, V6, RB7.2, U4). Behaviour-neutral under fsc. Every address in virtio.fs is typed per RC.md 9.1:
- Ring memory and the legacy blk queue (vqDescBase/AvailBase/UsedBase, blkReqBuf) are KPtr; descriptors are written through one vqWriteDesc with a DmaAddr.
- The per-queue context table vqCtxBase is a KPtr raw page (RC.md 9.3 shared table). It is allocated by a new vqCtxInit (). os/kernel.fs: the 4-line inline allocation becomes `vqCtxInit ()` (agreed with main and RB7/RB8, who rebase kernel.fs over this).
- Typed accessors vqGetK/vqGetI/vqSetI. New field +56 holds the per-queue last used length: vqUsedLenQ qi and vqUsedPending qi, so N2's vnPollUsed/vnUsedPending can drop their own copies.
- Modern transport: virtioPciFindCfgM returns MmioBase (64-bit BARs kept whole). virtioModernInit(WithFeatures)M, vqInitQueueModernM and vqNotifyModernM go through mmioStruct/mmioWr16. Queue address registers are written with dmaLo32/dmaHi32; the Hi words were always 0 before.
- BGA: bgaFb : MmioBase and bgaSetModeM.
- Typed twins for new code: vqSetDescD, vqSetDescChainD (DmaAddr), virtioBlkReadK (int64 sector, KPtr).
- The old int-address entry points stay as thin wrappers until their callers port: vqSetDesc, vqSetDescChain, virtioBlkRead, virtioPciFindCfg, virtioModernInit*, vqInitQueueModern, vqNotifyModern, vqCtxGet/vqCtxSet (used by N2's net.fs), and bgaFbAddr (kernel.fs, gpu_virtio.fs). Signatures are unchanged for net (N2), gpu/gpu_virtio (J/Ji/JB), vmx (H) and kernel.
- int32 report (K's v2) on virtio.fs: 0 certain/likely besides the wrappers' int->int64 CONV lines (those are intentional; they go when the callers port) and pageAllocContiguous (core, P3).
New claim scripts/storage/test_vscsi.sh: virtio-scsi oracle on pc and q35. Checks:
- queue up;
- READ CAPACITY equals the image's size;
- HELLO.TXT read over SCSI READ(10) with the host's content;
- WORLD.TXT written by the OS (WRITE(10)) is on the disk afterwards and matches the OS read-back;
- fsck.fat -n clean.
It follows the no-fallback EFI rule and prints the "EFI: <path> sha256=<16> built=<mtime>" line. No other test boots virtio-scsi today.
Why --after U4: master's fat32Proc (the virtio-scsi FAT path) never updates FSInfo, so after it creates WORLD.TXT the free-cluster count is stale and fsck.fat -n exits 1 ("Free cluster summary wrong"). This failed the first selftest of this set (selftest-V10-1216-071128). U4's fat32.fs invalidates FSInfo after the write (fat32FsInfoInvalidate), so the claim runs on top of it.

## Claims (tests)

    bash scripts/storage/test_vscsi.sh pc q35

## Selftest of this exact set

PASS 2026-12-16 10:10:01 in selftest-V10-1216-082657 (note: tested with since-landed dep(s) )

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
