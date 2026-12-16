# RB3 handoff (W3: runtime and OS execution model), wind-down 2026-12-16

Detailed log and ABI facts: `handoff/RB3/STATE.txt` (still true where not superseded below).
Unsubmitted work: `handoff/RB3/overlay/` (final files + one patch per set, NOTES.txt).
Helper scripts: `handoff/RB3/scripts/` (runset.sh = selftest then submit with identical args; wait*.sh = the
waiters that were queuing RB3.6/3.10/3.12, with the exact --desc texts).

## What RB3 owns
- rbt (../rbt-compiler, branch `fsc-os-w3`, worktree /home/dave/Dev/rbt-compiler-wt/w3):
  native-host runtime: compiler/Runtime/NativeHostLayout.fs, compiler/NativeHost/* (NativeHostPack,
  NativeHostStubs: rt_proc_entry, rt_closure_entry, rt_gc glue, rt_oom, rt_kernel_start; NativeHostRuntime:
  rt_gc_collect, rt_heap_window_init, rt_copy_graph incl. cleaner adoption), AotFrontDoor builtinEffects +
  verifyNoAlloc, test-native/NativeHostTests.fs.
- fsc OS layer v1: the `#if RBT` bodies of os/rt.fs and os/rt_boot.fs; all of os/stubs.fs; the os/raw.fs
  runtime wrappers and Raw.scratch rbt body; the base.fs port to the layer (console must stay NoAlloc);
  hw.fs console UART names (uartConsole/uartTxReady/panicPutByte/panicPutHex).
  os/rt_heap.fs (M8, not yet landed) is RB3 + RB8 jointly.

## rbt branch state
- `fsc-os-w3` = 53bffa94 (fast-forwarded to fsc-os; contains my 323502bb thunk arg-shift and 6ff3880a
  rt_copy_graph cleaner adoption, CHANGES 43 and 53). Nothing uncommitted (only an untracked test-native.out).
  Not pushed, not merged to master.

## Landed / submitted today (fsc merge queue)
- RB3/1216-072330 os/rbt_prelude.fs rbt-only runtime intrinsics (+ scripts/test_rbt_prelude.sh probe)
- RB3.2/1216-085645-4013542 os/raw.fs runtime wrappers (test_raw_rbt.sh)
- RB3.3/1216-095424-808975 os/stubs.fs native-entry contract (test_stubs_rbt.sh + efi)
- RB3.4/1216-103828-2201449 rt.fs/rt_boot.fs rbt bodies: proc table, per-proc heaps, spawn/switch/exit/yield,
  canary, roots, cleaners with adopt, gc, fsharpEntry*/isrFsharp (test_rt_rbt.sh + efi)
- RB3.5/1216-104456-2486264 CPU exception stubs (excStubInstall, 2 templates) + rt excStubsInstall,
  procOfContext, onCpuException panic "[PANIC] #UD (vector 6) err rip in proc NAME (pid N)"
- RB3.7/1216-104537-2509315 gcPressureAdd / gcCleanersLiveAll (fsc stubs filled by M.rtc)
- RB3.9/1216-105101-2696002 hw.fs console UART named once + NoAlloc panicPutByte/panicPutHex
- RB3.8/1216-105140-2715565 Raw.scratch: 64 own pages from rtScratchInit (kernel.fs after pageInit),
  canary checked at switches; host layer Raw names
- RB3.11/1216-110454-3019675 rtPanicPutDec with literal divisors (rbt #54 made variable divisors throw)
(Whether each has landed depends on the waves after 11:30; all were pending at wind-down.)

## Unsubmitted (overlay, see overlay/NOTES.txt for claims, desc and state)
1. RB3.6 guard pages (pageGuardP) --after RB3.8,RC.29. RC.29 was still in selftest. Z's IST set chains after it.
2. RB3.10 base.fs port --after Z.7(replacement),RB3.9,RB3.8,RC.33. Built and NoAlloc-checked with rbtc only;
   no fsc efi build or boot yet.
3. RB3.12 putS NoAlloc via strCharUnchecked --after RB3.10,RC.33.

## Open bugs / findings
- rbt #54 (pin 4191659f+): `x / y` with non-literal y has a DivideByZeroException path = allocation, so
  NoAlloc code may divide only by literals (fixed in rt by RB3.11, in base putd by RB3.10).
- Before rbt 11503d06, small [<NoAlloc>] functions were inlined and their bodies not checked (my probe
  `bad2` passed with 4191659f, is flagged with 11503d06). RC.33 bumps the pin; expect new NoAlloc failures
  in small helpers anywhere once it lands.
- Under rbt, string indexing `s.[i]` is bounds-checked (may throw) -> not NoAlloc; use strCharUnchecked
  (RB3.12).
- Z.7's pending chain (before Z's replacements) fails the efi build in Z.5's acpi_client.fs
  (int<bytes> vs int, lines 158-173); Z's replacement Z.5 covers it.
- No IST stacks yet: a stack overflow into a guard page makes the exception stub fault again -> #DF -> triple
  fault (Z's IST set, after RB3.6). Isolated-proc fault = panic today; kill + reschedule is S4.
- RB3.10 behaviour change: before putcLineInit, log-ring bytes are not kept and key events are dropped.

## Next steps, in order
1. When RC.29 is pending: queue RB3.6 (overlay patch), send id to Z.
2. When Z's replacement Z.7 and RC.33 are pending: queue RB3.10 (claims: test_base_noalloc_rbt,
   test_os_linetest, efi); first fsc build of the port, so expect fixes. Regenerate the base.fs hunk if Z.7's
   final base.fs differs from trackZ/z7base.
3. Then RB3.12 --after RB3.10,RC.33 (adds putS to the claim).
4. spawnIsolated rbt body (still failwith); rt_heap.fs (M8) fold with RB8; heap growth (VA remap); M2 heap
   sizing semantics; per-heap ctx mapping doc (docs/handoff/RC/ctx_mapping.md, RC owns docs/handoff/RC).

## Rulings / rules to keep
- OS code has no compiler/runtime knowledge: only rt.fs (and rt_str.fs for strings, raw.fs for scratch) know
  layouts; procOfContext is the only ctx -> pid path; nobody else subtracts 1568.
- Layer rules: typed addresses (KPtr, PAddr, IoPort, int<bytes>/<regoff>); no raw port/ptr intrinsics outside
  the layer; the console device is named once in hw.fs.
- Heap rules: many small semispace heaps; bulk data off-heap in ref-counted bufs released by cleaners; the
  kernel never allocates; procs talk by messages only. A heap array belongs to one heap (no shared int[]).
- Panic/exception paths are [<NoAlloc>], lock-free, hook-free; claims route through a [<NoAllocArg>] site.
- pageGuardP is RC-SHOOTDOWN: remap before free.
- docs/handoff/RC/ is RC's: send RC the lines, don't edit. fsc changes only via `w selftest` + `w submit` with
  identical args; one logical change per set; REMOVES <track>: in --desc when dropping chain lines.
- Scratch only in the session scratchpad; never /tmp; headless only, never DISPLAY :1; no mdai after 09:00.

## External inputs
None (no firmware or third-party versions involved). Pinned rbtc for local checks: RC's checkout
trackRC/rbtm (4191659f) and RB2's w2 build (11503d06), both used read-only.
