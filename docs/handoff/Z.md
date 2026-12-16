# Track Z handoff (2026-12-16 wind-down)

## What Z owns
- SMP / ap.fs bring-up pieces: the AP start path, the TLB shootdown wiring in ap.fs, and (assigned) IST stacks.
- The console section of os/base.fs: line-atomic console, putx, putc hook removal. RB3 now ports base.fs to the
  layer on top of Z.7 and owns the UART primitive (RB3.9 hw.fs: uartConsole, uartTxReady, panicPutByte/Hex).
- Ports of ioapic.fs (Z.4) and acpi_client.fs (Z.5); KPtr console port (Z.3); multi.sh EFI (Z.2).
- Earlier: repo consolidation (gitignore, imports, compiler/ move). That handoff is kept as
  handoff/Z/Z.md.prev-consolidation. Its open user decisions still stand: the reference blobs, fake*/ -> models/,
  and deleting ../gpu and ../fsc-amd.

## Landed today
Nothing new landed from Z today. All Z sets are still pending.

## Pending wave sets (R exports these)
| set | id | after | claim |
|---|---|---|---|
| Z   | 1216-051710-1035662 | - | line-atomic console (linetest) |
| Z.2 | 1216-051716-1038342 | - | multi.sh EFI |
| Z.3 | 1216-055112-2410310 | RC.2, Z.2 | KPtr console port; scripts/test_os_linetest.sh |
| Z.4 | 1216-062127-3445500 | - | ioapic.fs port |
| Z.5 | 1216-062629-3806425 | P, RC.3, Z.4 | acpi_client.fs port |
| Z.6 | 1216-070311-1053054 | - | putx leak fix (putxDigit + tail-recursive putxFrom); scripts/test_os_putx.sh. Its desc wrongly starts "Z.7:". |
| Z.7 | 1216-080147-2554035 | JB, Z.6 | putcHook removal (hk.patch); linetest |

The pending Z.3, Z.5 and Z.7 are PRE-RC.22. They must be replaced by the retyped versions; see "Unsubmitted"
and the next steps. RB3 found that the current chain fails the efi build in Z.5's acpi_client.fs at lines
158-173 (int<bytes> vs int); the retyped Z.5 fixes the RC.22 part.

## Unsubmitted work (handoff/Z/overlay/, see overlay/NOTES.txt for details)
1. overlay/r22/: the RC.22 retypes of Z.3, Z.5 and Z.7, plus run.sh, which selftests and submits them with --replace in
   order. Z.3 passed its selftest once (09:00); the submit was refused because the old RC.22 did not compose.
   RC.22 is now 1216-103716-2168102. The rerun was killed while queued at wind-down.
2. overlay/tlb/: the all-CPU TLB shootdown set. It builds, but its smp4 boot FAILS with #UD (see "Open bugs").
   ap.fs still has [TLBDBG] debug prints.
3. overlay/ist/: the IST stacks, guard pages under fsc native proc stacks, and the stack-overflow claim. Not built.
4. overlay/z7base/: base.fs as it will look after the replacement Z.7 (RB3 needs it).

## Open bugs
**TLB shootdown IPI: #UD on the AP.** fsc build, smp4, run_fake_gpu_vfio_user, fw_cfg opt/fsc/tlbtest. Log:
`[TLB] shootdown vector=50`, then `[SMP] 4 CPUs online`, then on the first shootdown
`*** KERNEL PANIC: #UD invalid opcode vector=6 cpu=1 pid=0 RIP=0x18d3210 RSP=0x2eb7fa8 CR3=0x77801000`,
with `[rsp]` = apEntry+0x5dbf.

What is known:
- 0x18d3210 is (by allocation order) stub arena page + 0x200 (the first block) + 16, which is the first byte of the
  first stub, isrTlbFlushStub.
- `[rsp]` being apEntry fits the IPI arriving while the AP spins in apEntry, with the fault at the stub's first
  instruction. A `call` from apEntry would give the same `[rsp]`, so that is not ruled out.

Ruled out:
- The template bytes. They were checked with objdump: push rax/rcx, mov rax,cr4, and so on.
- stubInstall's copy loop and Raw.wr8 under fsc (ptrWrite8). Both look right.
- The gate format. It matches proc.fs idtSetEntry, with the same currentCS.

Not yet checked:
- (a) The arena memory at IPI time: is it overwritten or zeroed, or allocated twice? pageAllocP and the old
  pageAllocContiguous may hand out the same frames.
- (b) Whether the arena is really at 0x18d3000.
- (c) Whether a large-page split (lyrPageSplit) during the test's UC remap of a nearby page mis-maps the arena's
  2 MB region. The split code looked right on reading.

Next diagnostic: the [TLBDBG] build in overlay/tlb/os/ap.fs prints the gate target and the stub's first 16 bytes
at install time and just before the test. It never got a VM slot because of the wave gate.

## Next steps, in order
1. Re-run overlay/r22/run.sh (B_PRIORITY=rbt). It selftests and submits Z.3, then Z.5, then Z.7 with --replace on
   RC.22/1216-103716-2168102. If Z.5 fails the efi build on RC.30's types, fix acpi_client.fs lines 158-173.
   Send the new Z.7 id to RB3 (a48a58984e16c53ff), who chains the base.fs port --after Z.7 by label.
2. TLB set:
   - boot the [TLBDBG] build (overlay/tlb) and fix the #UD;
   - remove the debug prints;
   - when RC.29 has an id, rebuild the patch against the chain RC.29, RB8.vec, RB3.3 (+RC.30 if needed);
   - `w selftest` with claims test_os_tlb_shootdown.sh, test_stubs_rbt.sh and RC.29's claims, then submit;
   - send the id to RB8 (it chains irqWaitAlloc after it), RC and main.
3. IST set:
   - chain it after the TLB set, RB3.5 (1216-104456-2486264) and RB3.6 (id comes from RB3 after RC.29);
   - wire excIstApply after excStubsInstall;
   - build, then boot scripts/test_os_stack_overflow.sh;
   - coordinate the usermode.fs edits with RB8.
4. Watch Z through Z.7 land and fix any rejections.

## Rulings to keep
- Architecture: processes interact ONLY by ring messages plus refcounted buf handles. No cross-proc closures or
  hooks. ISRs only set a WaitFlag or wake a waiter. The shootdown is therefore data plus plain layer functions,
  never a registered closure.
- Layer v1:
  - no raw PTE or LAPIC pokes outside the layer (hw.fs, page.fs, stubs.fs);
  - typed int<bytes>, int<regoff> and int<vector>;
  - deadlines only through time.fs Deadline;
  - never use kptrOfObj on arrays or strings as raw memory;
  - no new helper inventions beyond RC's v1 without RC's OK.
- RC contracts for Z:
  - IST1 = #DF/NMI/#MC, IST2 = #PF, IST3 reserved; re-apply the IST bits after excStubsInstall;
  - pageGuardP, pageUnmapRangeP and lyrPageMapRange call lyrPageShootdown when APs are up (the one-page assert stays);
  - the shootdown waits 100 ms, then panics naming the missing count; its lock is spun with interrupts on;
  - global pages are handled by the PGE toggle.
- GC heaps hold data only. PID 0 must not allocate.
- Wave protocol:
  - no direct edits to the shared tree; patch/overlay + selftest, then submit with identical args;
  - B_PRIORITY=rbt for rbt work;
  - use `b run --timeout N`, never an outer `timeout` (it killed a queued run);
  - never DISPLAY=:1, never /tmp, no mdai.

## External inputs
None. The rbtc used for probes was built from rbt-compiler fsc-os 99dea2c9 in scratch (trackZ/rbt). It was not
committed, and Z has no rbt-compiler branch.
