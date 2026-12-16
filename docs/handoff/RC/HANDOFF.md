# Track RC handoff (2026-12-16 wind-down): rbt port master plan

RC leads the OS move from fsc to ../rbt-compiler. The goals are 32-bit heap offsets, no fsc dialect (`int` is
32-bit, addresses are int64 behind typed abstractions), and a hardware/runtime abstraction LAYER that every
driver track ports onto. The full design doc is repo-docs/RC.md (= docs/handoff/RC.md); §9 is the work plan,
§9.1 the int32 API decisions, §9.3 module state. The layer interface is repo-docs/RC/layer/v1/*.fsi, and the
file-owner map is repo-docs/RC/owners.txt. The repo copies are uncommitted and R commits them; the copies
here are the updated ones.

## What RC owns
- Layer files: os/units.fs, os/raw.fs (the only file that knows runtime or object layout), os/addr.fs (KPtr/PAddr/DmaAddr/
  MMIO/handles), os/mem.fs (bulk ops, crc, overlay), os/dev.fs (BAR/MSI/vector), os/hw.fs, os/time.fs; the
  layer map calls in os/page.fs. Plus scripts/check_hw_abstraction.sh (the layer lint + ratchets),
  scripts/retype_offsets.py, scripts/test_addr/hw/mem/dev/page_int32/retype_offsets.sh.
- tools/build/rbt.pin and the rbt fsc-os integration branch (RC merges the streams; never master, never push).
- docs/handoff/RC.md, docs/handoff/RC/ (layer/v1 interface, owners.txt, audits).

## Landed today (wave 1216-103245, 11:12, baseline 57ea37a775fdf1c4)
RC.8 065539-559221, RC.9 065644-651560, RC.10 070044-919842, RC.11 071125-1338360, RC.13 073958-1674702,
RC.14 075737-2170284, RC.15 080441-2694604, RC.16 080741-2757821, RC.18 080637-2737471, RC.19 081347-2936002,
RC.20 082137-3202517, RC.21 082547-3252210 (all ids prefixed 1216-). Earlier waves landed RC..RC.6.

## REJECTED at 11:40 (wave 1216-111229): must be resubmitted (submissions in handoff/RC/rejected-sets/)
Culprit "unattributable together": the failing items were claim:N2:3, claim:RB3:0, claim:RB7.6:0, host-paths,
keep:R2:0 and keep:RB7:0. No RC claim failed. Rejected sets leave the queue.
- RC.22/1216-103716-2168102 (KPtr offsets int<bytes>, the flag day; --after RC.21,RB5,RB7.4,RB7.7,RB7.9; 7 claims). It is
  a --patch on baseline + chain; its test_page_int32.sh is RB7.4/1216-103130-2042982's file plus two <bytes> edits.
  MANY sets chain after RC.22. Resubmit it FIRST, unchanged (selftest, then submit with the meta's desc/tests/after).
- RC.7/1216-064108-12465 (pin 51b01f63, after RC.6): head of the pin chain RC.12 -> RC.24 -> RC.27 -> RC.32 -> RC.33.
- RC.17/1216-080546-2721111 (docs: OS_TRACKS.txt governing rules; RC.23 chains after it).
Before resubmitting, check the wave report's failing items (N2:3, RB3:0, RB7.6:0, host-paths) with their
owners: if one of them is real and needs RC.22's typing, fix it in the same chain.

## Pending (R exports them to docs/handoff/RC/sets/)
| set | id | --after | claims |
|---|---|---|---|
| RC.12 | 1216-071840-1488613 | RC.7 | test_rbtc_pin (pin 5c512101) |
| RC.24 | 1216-085310-3948045 | RC.12 | test_rbtc_pin (pin 61177bf7) |
| RC.27 | 1216-101700-1500297 | RC.24 | test_rbtc_pin (pin 4191659f, rbt #52-#54) |
| RC.32 | 1216-103956-2327863 | RC.27 | test_rbtc_pin (pin 53bffa94, #55) |
| RC.33 | 1216-111325-3506896 | RC.32 | test_rbtc_pin (pin 11503d06, #56) |
| RC.23 | 1216-090140-4096326 | RC.22,RC.17 | check_hw_abstraction --report; test_rbt_handoff_docs |
| RC.25 | 1216-090139-4096125 | RC.22 | test_retype_offsets |
| RC.26 | 1216-090233-4131378 | RC.25 | test_retype_offsets |
| RC.28 | 1216-103851-2216723 | RC.22,RB3.2 | test_addr, test_hw, test_mem, test_dev, check_hw_abstraction (kScratch/Raw.scratch) |
| RC.30 | 1216-104211-2398994 | RC.28,RB5 | test_mem, test_addr, test_page_int32, check_hw_abstraction (length rule, kCopyL/kZeroL, memmove kCopy, SpinLock, overlay) |
Every set chaining on RC.22/RC.7/RC.17 is now DEFERRED until those three are back in the queue.

## Unsubmitted work (handoff/RC/overlay/, NOTES.txt there)
- RC.29: page.fs/dev.fs map calls honour the requested attributes: flags, a large page is split when its
  caching differs, a present PTE is rewritten, unmap, pageAnyMappedP, pageGuardP (one page, RC-SHOOTDOWN),
  barMapMem write-back, barUnmap, barWithMappingMem. --after RC.28,RB8.vec. It passed 4/5 claims; the
  os_test q35 pc claim never got a VM.
  E, J, Z and RB3 wait for its id: E's encoder, J's ivshmem probe (Jv) and Z's shootdown chain after it, and so does RB3.6 (guard pages).
- RC.33 resubmission with every rbt claim (main's order): ../scripts/run33b.sh. It passed 6/7 claims; test_osimg_rbtc
  never got a VM. Resubmit with --replace once RB2.2 and RB7.10 are pending.

## Pin history (tools/build/rbt.pin; rbt-compiler branch fsc-os)
51b01f63 (RC.7) -> 5c512101 (RC.12, rebased on rbt master f4c09c08) -> 61177bf7 (RC.24) -> 4191659f (RC.27:
#52 NoAllocArg, #53 rt_copy_graph cleaners, #54 .NET division semantics, uncaught AOT throw = ud2) -> 53bffa94
(RC.32: #55 CAS-loop check; cpu_cmpxchg64/cpu_read_flags already matched KX) -> 11503d06 (RC.33: #56 bare
[<NoAlloc>] bodies kept out of line so they are checked; str_char_unchecked). test-native was ALL 23 GROUPS
PASSED on every pin, and rbtc --kernel had nothing undefined.

## rbt branch state
- ../rbt-compiler fsc-os = 11503d06 (worktree scratchpad/trackRC/rbtwt; clean apart from untracked scratch).
  Stream branches fsc-os-wN belong to their tracks (RB2: fsc-os-w2x/w2y, both merged; RB6: fsc-os-w7/w7b, merged).
  rc-merge-w2d is in worktree scratchpad/trackRC/rbtm (old, merged). Nothing of RC's is uncommitted.
- Each change is one commit with a CHANGES-fsc-os.md entry, Co-Authored-By, and the author taken from `git log -1
  --format=%an/%ae 5b82169a`. test-native must stay green. Run it with
  `tools/build/b slot --tag RC-native-rbt --ship <wt> --ship scripts -- scripts/rbt_native.sh <wt> nocore`
  (handoff/RC/scripts). A tag naming rbt or rb<digit> gets S-gate VM priority.

## Rulings from main to keep (all in repo-docs/RC.md)
- Layer: OS code above the layer has no raw intrinsics, no object-layout or runtime knowledge (raw.fs only), and F# units
  everywhere. `#if` outside the layer may test ADDR64 only. Opaque value types are used through accessors only.
  String helpers live only in rt_str.fs.
  rt.fs hooks are fsc-only, carry a removal schedule, and are counted by the RC-HOOK ratchet.
  pci_compat.fs (RB8) and rt_heap.fs (M8) are temporary and counted in temp_baseline: lower the counts as they shrink.
  The Deadline lint is required. A weak negative control means strengthen the test.
- Lengths: offsets are int<bytes>. Kernel bulk-op lengths are int<bytes>; the L forms (kCopyL/kZeroL/kAddL)
  take int64<bytes> for >2 GB. Whole-memory quantities are int64<bytes>. Process-level APIs use int<bytes> only.
- Mapping: a layer map call never silently returns other attributes than requested. A driver maps only its own
  BARs. ivshmem identity comes from the magic at offset 0; size is a prefilter only (barWithMappingMem).
  pageGuardP is exactly one page, with reasons (a) and (b) documented, until Z's shootdown.
  Shootdown = data + layer code; no cross-process closures. IST1-3 belong to Z. pciFindClass uses the V6 form (cls sub progif nth).
- Host-Raw parity: every public os/raw.fs name (any #if branch) also exists in tools/hostbuild/layer/Raw.fs,
  in the same set (RB6.hb.3 enforces it in the lint, even with --report).
- NoAlloc under rbt: since 11503d06 every [<NoAlloc>] body is checked. NoAlloc code divides only by non-zero
  literals (since #54 a variable divisor can throw). putS becomes NoAlloc via RB3.12 (str_char_unchecked).
  Panic output goes through hw.fs panicPutByte/panicPutHex (RB3.9; uartConsole is the single port definition).
- A pin bump's selftest runs every queued rbt claim (main's order for RC.33).
- Process: "Don't spawn agents for tracks; ask main." Messages carry ids or requests only. Never /tmp. Builds go
  through b slot. Commit nothing to the fsc repo. Don't touch compiler/ (K owns it).

## Open bugs / known issues
- fsc JIT nested-module values segfaulted (raw.fs embedded as `module Raw =` in the layer tests). K fixed it as KN/1216-105136-2714131
  (pending, urgent). RC.28 works around it (stateless Raw.scratch), and that stays correct after KN.
- `w` with a full overlay whose recorded base is stale: refused as "conflict with baseline + chain". Fix: submit as
  --patch against the composed chain (scripts/compose_chain.py materializes baseline + --after chain).

## Next steps, in order
1. Resubmit RC.7, RC.17 and RC.22 (rejected-sets/), after checking the failing items of wave 1216-111229.
2. Submit RC.29 (overlay/; run29.sh args). The os_test q35 pc claim must pass. Send the id to E, J, Z and RB3.
3. Resubmit RC.33 with all rbt claims (run33b.sh) once RB2.2 and RB7.10 are pending. Send the id to RB3 (RB3.10 and RB3.12 chain after it).
4. RC.31: kCas64, spinLockIrq/spinUnlockIrq (needs K's KX: cpuCmpxchg64/cpuReadFlags; K is re-selftesting KB->KX->KD),
   overlayAt/overlaySize (needs KV). Add `dmaOfDevice` to addr.fs (owners.txt TODO, J3's gpuDmaOfLmem).
5. Lower the temp_baseline counts as pci_compat.fs and rt_heap.fs shrink.
6. S-gates: S1 and S2 passed. S3 is drivers on the layer (per-track owners in owners.txt), S4 is ring 3 + SMP under rbt, S5 is the full gate and the flip.

## Port owners (repo-docs/RC/owners.txt is authoritative)
Storage V, net N2, igc I (+ fresh agent per RB6's HANDOFF-igc-pilot), xhci L (W after), input/ACPI T,
display J2, gpu J, GT J3, console/ioapic/acpi_client Z, core proc/ipc/page/kernel/base/ap/usermode RB8/RB7
(base.fs port = RB3.10), pci RB7/RB8, crypto C, vmx H, rt/runtime RB3, rbt compiler RB2, host build RB6, mem/ipc M.

## External inputs
None. rbt-compiler is local (../rbt-compiler). Its NuGet.Config names a private registry: never hunt for
credentials, run .forge/publish-nuget, or push.

## Files here
handoff/RC/overlay/ (RC.29 files + NOTES.txt), handoff/RC/patches/, handoff/RC/rejected-sets/,
handoff/RC/scripts/ (run*.sh, compose_chain.py, rbt_native.sh), handoff/RC/repo-docs/ (updated docs/handoff/RC*).
