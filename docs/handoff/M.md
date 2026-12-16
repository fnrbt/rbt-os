# Track M (OS process model: per-proc small GC heaps, out-of-heap ref-counted bufs, IPC)

## Owns
- os/ipc.fs: rings (handles, from M7a), msgs (handles, M6a), bufs (pool, capabilities, scatter bufs, ring-3 mapping),
  and the CML section (M7b, not started).
- os/proc.fs: spawn/exit/reap, per-proc GC heap sizing, pause stats, sync/yield, ringSendBuf/ringRecvBuf/bufGive/
  bufShare.
- os/rt_heap.fs (M8): the fsc GC heap policy and the spawn graph copy, moved verbatim from ipc.fs. RB3/RB7 own its
  future. RC.23 ratchet: <= 900 code lines, shrink only.
- The fsc branch of the rt.fs cleaner section (M7a): cleanerKind/cleanerKindWithAdopt/cleanerAdd/cleanersDrain,
  gcPressureAdd and gcCleanersLiveAll. The rbt branch is RB3's.
- os/mbench.fs (proof procs).
- Scripts: scripts/mbench_check.sh, smp_yield_stress.sh, msgcap_check.sh, bufcap_audit.sh, blkfs_check.sh.
- os/blk.fs and the fat32/jfs bdev-client glue (since U4).
- Docs: handoff/M/BUFS.md (buf API and ownership rules), handoff/M/BRIEF.md (original brief),
  handoff/M/notes_adoption.txt (what other tracks must change, including the M7a API changes).

## Landed today
- None of M's sets landed today.

## Pending (in the wave queue; R exports these)
- **M2/1216-044614-682714** (--after M)
  - Content: process-model GC policy and SMP/runtime fixes.
  - Status: on CULPRIT hold (mq-hold) from wave 1216-084121. Its scripts hard-coded /usr/share/OVMF. The fix is in
    handoff/M/overlay/M2 (resubmit with --replace; R's watcher releases the hold when it is resubmitted).
- **M3/1216-023816-3186827** (old M3): buf capabilities, large bufs, and the bufcap gate item. Needs the same OVMF
  fix: overlay/M3.
- **M4/1216-031712-3597233** (--after M3,U4)
  - Content: VFS handle-mode write and per-client VFS rings.
  - Needs the same OVMF fix: overlay/M4.

## Unsubmitted work
In handoff/M/overlay/<SET>/, with full state in handoff/M/overlay/NOTES.txt and descriptions in handoff/M/desc/.
- M2, M3, M4: the pending sets plus the OVMF fix, i.e. `source scripts/hostfiles.sh` and boot with "$OVMF_CODE".
- M6a (--after M3): msg handles. Compiled; msgcap passed before the OVMF fix.
- M8 (--after M6a): new os/rt_heap.fs. Compiled.
- **M7a** (--after M8, RC.22, RB8/1216-102248-1703088, Tb, RB3.7/1216-104537-2509315, RC.30/1216-104211-2398994)
  - Content: ipc.fs on layer v1 and the fsc cleaners moved into rt.fs; M.rtc is folded in.
  - The fsc full OS compile passes (EXIT=0).
  - The boot re-test is still owed. The first boot hit a #PF at module init (cleanerKindWithAdopt called pageAlloc
    before pageInit). It is fixed in the overlay with a boot-heap kind array, but that fix is untested.

## Open bugs / evidence
- **M7a boot #PF** (before the fix)
  - Symptom: UEFI exception at RIP inside cleanerKindWithAdopt (map offset 0x26ac1e = code base + stub 0xA763),
    with RSP=0 and CR2=-8.
  - Cause: module-level `let bufKind = cleanerKindWithAdopt ...` in ipc.fs runs before kernel init.
  - Rule from now on: rt functions callable from module level must not allocate pages.
- **Ring tables use a whole page per lock word** (ringTabLock, rtCellLock). They should move to kStaticBlock or
  Raw.scratch (RC.28) once that is in the tree.
- **ipc.fs CML section** still uses ptrRead32/ptrWrite32 (WaitFlag). This is M7b and needs an rt IrqWait
  implementation (irqWaitAlloc); rt.fs doesn't have one yet.
- **Legacy int forms still in use:**
  - `msgPayload` and `bufAddr` carry `// int32-port` tags listing their callers.
  - jfs.fs has one tagged kCopy over int addresses.
  - Delete each int form in the set that ports its last caller (RC's rule).
- **proc.fs** still reads the ctx gst serial (its own copy) for ringOwnerAlive, procSerialOf and the reap sweep.
  Next: move these onto ipcSerialOfPid and drop gstSerial from rt_heap.fs.

## Next steps, in order
1. Resubmit M2 with the OVMF fix: `w selftest M2 overlay/M2 --after M` with the tests in NOTES, then
   `w submit M2 ... --replace --after M`. R's priority watcher covers M selftests.
2. M3 (`--replace --after M2`), then M4 (`--replace --after M3,U4`).
3. M6a (`--after M3`), then M8 (`--after M6a`). Descriptions are in desc/; desc/chain*.sh are the driver scripts used.
4. M7a:
   - Rebuild the composed tree and boot msgcap + mbench. Expect:
     - `[MSGCAP-T] rt=1 stale=1 reuse=1 range=1 ringh=1 xproc=500 bad=0 leak=0`;
     - mbench churn with adopted children and LEAKS=0.
   - Then selftest and submit with the --after list above.
   - On "drops pre-wave line" warnings, fold the predecessor's hunks into the overlay. T's input/kernel hunks are
     already folded in.
5. M7b: CML typing (Event, WaitIrq of IrqWait, syncUs/syncUntil returning voption), once rt has IrqWait.
6. Measurement report (user brief):
   - dozens of procs;
   - pause p50/p99/max against the old 256K heaps (mbench boundary/churn phases);
   - zero-copy copy counts;
   - no leaks;
   - smp4.
   Then the final report, built from notes_adoption.txt.

## Rulings to keep
- **Port principles (main):**
  - abstract the hardware;
  - no compiler or runtime knowledge outside rt*.fs/stubs.fs. Context size and offsets are rt.fs's alone, so
    ipc.fs must not name ctx offsets;
  - F# units on dimensioned values;
  - widening int to int64 alone is not a port.
- **Layer (RC):**
  - every layer signature takes int<bytes>; use kCopyL/kZeroL for int64 lengths;
  - new memory views use `[<Struct; RawOverlay>]` with overlay<'T> (kStruct is a legacy alias);
  - locks use SpinLock/spinLockK;
  - a legacy int form stays only with an `int32-port` tag and a K twin;
  - a new compat file needs RC's temp_baseline entry and a removal trigger.
- **Heap rule:** no proc-heap pointers in module mutables, and no proc calls another proc's closure. Cleaner kinds
  are made at module level and refused after procRtHooksInit (rtBootDone).
- **procBlockOf pid bytes 0..63** belong to ipc.fs (IpcProc: Serial, SerialOk, Pid, CapStrict, CapImplicit,
  CapDenied).
- **Scripts:** boot with scripts/hostfiles.sh variables only; no literal /usr/share/OVMF, /lib/firmware or
  /lib/modules.
- **Wave protocol:** a submit needs a PASSing selftest within 24 h (no --untested); no edits to docs/handoff
  (RC's); B_PRIORITY=rbt for rbt work.

## External inputs
- None (QEMU q35 + OVMF via hostfiles.sh; no firmware; no mdai use).
