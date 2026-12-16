# RB8 handoff (2026-12-16, wind-down). Also covers the RB7 sets RB8 inherited.

## Ownership
- OS core int32/rbt port of: os/pci.fs (+ new os/pci_compat.fs), os/page.fs follow-ups, rt.fs pieces
  (fsc hook install, procBlock fast path, irqWaitAlloc, fsc placeholders RB3 leaves), dev.fs vectorAlloc/msiProgram,
  os/rbt_prelude.fs (RB7's), later base.fs, ipc/proc moves, ap.fs, usermode.fs, kernel.fs (last).
- Layer owner is RC. RB3 owns rt RBT bodies and stubs.fs. M owns ipc.fs. Z owns the IPI TLB shootdown.

## Landed today (wave e801f8b, 1216-103245)
RB7/1216-101330-1348760 (rbt_prelude + typeIdOf + RBTC_LAYER gate), RB7.4/1216-103130-2042982 (page.fs int32 +
test_page_int32 loading units/raw), RB7.5, RB7.7, RB7.8, RB7.9.

## Pending wave sets (R exports them to docs/handoff/RB8|RB7*/sets/)
| set | id | --after | claims |
|---|---|---|---|
| RB8 (rt fsc hook install) | 1216-102248-1703088 | RB7.9 | check_hw_abstraction --report; test_boot_rt_hooks.sh |
| RB8.vec (vectorAlloc, msiProgram, lyrVectorReserved) | 1216-094556-658905 | RC.22 | test_vector_alloc.sh; lint |
| RB8.s5 (pci.fs ports -> hw.fs io*) | 1216-102741-1889465 | RB7.13 | b path efi; test_boot_pci.sh |
| RB7.13 (pci.fs S1 cfg wrappers) | 1216-101028-1202892 | RC.21,RB7.9 | lint; efi; test_boot_pci.sh |
| RB7.11 (no ctxMemoryMap in ap/pci) | 1216-103247-2060579 | RB7.9 | grep; test_boot_memmap; SMP=4 test_boot_memmap |
| RB7.12 (overlay sign/width parity) | 1216-085953-4068880 | KS,RB7.10,RC.24 | test_struct_sign_parity.sh |
| RB7.10 | 1216-081738-3068307 | RB7.6,KV | test_rbt_prelude.sh |
| RB7.6 | 1216-073159-1607025 | RB7.5,RB3 | test_rbt_prelude.sh |
| RB7.2 (raw overlay attr) | 1216-055912-2808519 | RC.4,L,M2,P,V6,RB7 | test_raw_overlay_attr.sh |
| RB7.3 | 1216-062142-3453454 | RB7.2 | test_raw_overlay_regs.sh |

## Unsubmitted work
handoff/RB8/overlay/{s2,s3,pb,irq,rb7kx} + NOTES.txt (state, chains, what each needs). Descs and exact
selftest+submit scripts: handoff/RB8/descs/ (run_s2.sh, run_pb.sh; paths point at trackRB8 scratch, adjust).
- s2 (pci.fs ACPI onto typed ptrs): built + lint PASS; boot claims never got a VM. Desc has REMOVES RB7.11/RB7.13.
- pb (procBlock fast path + spawn race fix): built + lint PASS; boot claim never got a VM. Desc has REMOVES RB7.9.
- s3 (pci_compat.fs): stale, rebuild from s2. irq (irqWaitAlloc): not built. rb7kx (KX stubs): needs KX id.
- rbt-compiler: nothing uncommitted. Branch fsc-os-rb8b at 351d98a0 (== fsc-os at RB7's handoff), worktree
  /home/dave/Dev/rbt-compiler-wt/rb8. fsc-os-rb8 is stale, leave it.

## Open bugs
- FIXED in pb (unsubmitted): rt.fs fsc spawnProc ran rtProcBlockReset after the proc was READY. On SMP the proc
  could already have written its block (M's IpcProc fields at +0..63) and get wiped. Fix zeroes + binds in procMakeCtx.
- Latent: WF's fixed vectors 0x78/0x79 lie inside V's bdev pool 0x60-0x7F. Reported to V, WF, main; owners are to
  move to vectorAlloc. lyrVectorReserved (dev.fs, RB8.vec) lists every fixed vector with its owner.
- Kernel/AP fsc ctx is 224 (232 with KC) bytes on the UEFI stack with the function table right after it, so ctx
  offsets >= 232 (incl. rt.fs gc stats at ctx+2048) are NOT safe on the kernel/AP ctx; only native procs' ctx.

## Next steps, in order
1. Selftest + submit pb (descs/run_pb.sh). Tell M the id (M7a chains after it).
2. Selftest + submit s2 (descs/run_s2.sh); re-merge pci.fs if the chain landed meanwhile.
3. Rebuild s3 from s2 (pci.fs minus MSI-X + pci_compat.fs + files.txt line after dev.fs), --after RB8.s2,RB7.2.
4. rb7kx: KX was NOT submitted at wind-down (saved in handoff/K/overlay/; K's int32 prelude also lacks
   typeIdOf, see handoff/K/NOTES.txt). Once KX is queued: rebase rb7kx onto baseline, selftest --after KX, submit.
5. irq: files.txt move (page, dev, pci_compat, rt), --after RB8.pb,RB3.3,RB3.4,RB8.vec,<Z's set>; build, add a
   claim (vector fires -> irqWaitCount bumps), submit, send WF a95c861b3c0a6677e the id.
6. Fill fsc placeholders RB3 left in rt.fs ("RB8: ..."): fsharpEntry1/2/Free, rtFsharpEntryUnit, callCode0..3
   (stubs.fs), cleanerKindWithAdopt.
7. S4: pciScan -> V6 pci_enum (pciFindClass cls sub progif nth, decided).
8. page.fs cleanup (ctxRead64/cpu*Cr*/cpuReadRsp -> Raw / rt_boot; keep pageAllocContiguousP/K, pageFreeP,
   pageMapIdentityRangeP signatures for RB6's host fakes).
9. base.fs lock cells (Z: putcLineLock/logRingLock int[] -> baseRaw block), base.fs port.
10. usermode.fs port --after La (L/1216-052705-1238971), M2: keep umTimerEmitRearm, umQuantumCut/umQuantumCount
    (flag 0; Lb flips it), STAR[63:48]=0x13; send L af8e56be9d7fdb5b4 the diff first.
11. Adopt Z's lapicIpiOthers/lapicIcrIdle (Z adds them to hw.fs) when moving LAPIC into the layer.
12. kernel.fs port last, --after V10/1216-101005-1196937 (keep V's int-address wrappers).

## Rulings to keep
- Hardware behind the layer (units/raw/addr/time/hw/dev/rt); no compiler/runtime knowledge outside it; units of
  measure everywhere; offsets int<bytes> after RC.22. Opaque layer types only through functions, never fields.
- No local helpers duplicating the layer. Temporary compat code marked `// RC-HOOK: ...` (RC-COMPAT for pci_compat);
  the ratchet in check_hw_abstraction.sh only goes down (RC-HOOK 13 in rt.fs).
- lyr* names are layer-internal. Raw is not AutoOpen. Layer file order: rc_attrs, units, raw, addr, time, hw,
  stubs, base, rt_str, rt_boot, pci, ioapic, page, dev, pci_compat, rt, virtio, ... (dev before rt: RC-approved).
- pciFindClass uses V6's `cls sub progif nth`. procBlock +0..63 reserved for M's IpcProc.
- Message other tracks only with ids or requests, never status-only (main).
- Merge queue only (w selftest, then w submit; no --untested); builds/VMs only via tools/build/b; no /tmp; no mdai;
  no GUI on :1; rbt only on fsc-os / fsc-os-rb8* branches, no push.
- Overlays must not hold *.orig/*.rej (w now refuses them). A resubmit over a pending set needs --replace.
  Dropping chain or landed lines needs `REMOVES <track>:<why>` in --desc.

## External inputs
None (no firmware or external versions in this track).
