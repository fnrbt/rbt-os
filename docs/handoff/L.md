# Track L (OS core): handoff

## What L owns
- os/:
  - base, pci, page, proc (apart from M's spawn/heap parts)
  - usermode (ring-3 isolated procs), user_blobs
  - kernel (init order), net, tcp, xhci (USB host + HID + PS/2), blk, vmx, ap (SMP schedulers), virtio, jfs
  - user/hello.c
- Subsystems:
  - scheduler: BSP loop in kernel.fs, AP loop in ap.fs, sync/syncBlock + timer heap + idle HLT in proc.fs
  - ring-3 isolated procs: GDT/TSS/SYSCALL, LAPIC preemption on vector 48, FXSAVE/XSAVE, ICBs
  - console
  - USB HID input path (through T's input.fs rings)

## Landed
Nothing of L's from tonight has landed. L/1214-213305 landed in an earlier wave (pre-handoff). Wave 7 (1215-014613) rejected L for failing its own claims L:2 (irqstorm) and L:3 (smp4 soak), and deferred LU and LX behind it.

## Pending sets (R exports these to branches)
| set | after | claims |
|---|---|---|
| L/1215-033249-2237340 | — | test_os_sleep, test_os_ring3_latency, test_os_irqstorm, test_os_smp4_soak |
| LU/1215-032842-2181135 | L (T landed) | test_os_usb_input |
| LX/1215-032758-2171889 | L | test_os_xmm_preempt |
| LM/1215-033250-2237416 | LX, LU | test_os_r3_multi (SMP 1 and 4), test_os_xmm_preempt (SMP 1 and 4) |

All four are rebased on bb5b678.

**L contents** (the scheduler/quantum/wake fix that N2, J, J2 and H wait on):
- kernel heap freeze
- idle HLT with LAPIC one-shot
- ring-3 #UD fix
- 2 ms / 500 µs ring-3 quantum, capped at the next deadline
- sleep syscall 0x61
- isrWake helper
- STAR[63:48]=0x13: the KVM/AMD #GP(0x18) fix. Verified under KVM: wave 7's os-kvm runs show no #GP and continuous ring-3 output.
- Wave-7 fixes, all in this resubmission:
  - (a) Timer heap holds one entry per pid (proc.fs timerInsert/timerFind/timerUpdate).
  - (b) No unlocked checkTimers in the BSP idle path (kernel.fs).
  - (c) A due deadline skips ring 3 for at most 2 turns in a row (usermode umDueSkip).
  - (d) The host's [SCHED] report stays quiet while ring 3 is mid-line (umOff_MidLine = 1264). Without this, os-kvm's "Hello from C in ring 3!" match failed because KVM preempted mid-line.

**LU**: USB HID through T's input rings. This resubmission also removes a duplicated `tpdStart (); ecStart ()` block: T landed those calls, and the old LU copy re-added them, so the touchpad probe and EC proc started twice.

**LX**: ring-3 FXSAVE/XSAVE save/restore.

**LM**: multi isolated procs:
- per-proc ICB page with its own stubs
- umCurTable[LAPIC id]
- a shared vector-48 entry
- LSTAR and TSS.RSP0 written per dispatch
- fw_cfg opt/fsc/r3multi=n and xmmtest=n (seeded per proc), xmmnosave
- proc.fs: delaySleepHook replaced by delaySleepCode, a raw PID-0 closure address (M's per-proc-globals note)

## Failure analysis (wave 7, logs in .cache/wave/waves/1215-014613/)
- **claim:L:3 smp4 soak**: ring-3 heartbeat dots stop a few seconds after boot.
  - Reproduced locally on the L+LU+LX+LM chain.
  - QEMU monitor dump: all 4 CPUs in the idle `sti;hlt` stub with IF=1. That is a lost wakeup: the ring-3 host sleeps (syscall 0x61 → sync Never) and nothing ever wakes it.
  - Wave leave-one-out: minus-LU passes (117 dot runs). L alone, via `w selftest L ... --after P`, passed both irqstorm and soak.
  - Causes found:
    - (1) The duplicate tpdStart/ecStart from the LU merge: an extra EC proc doing 50 ms timed syncs.
    - (2) The 64-entry timer heap silently dropped inserts when full. Every timed sync woken early by its event left a stale entry until its deadline, so with enough procs the heap filled and a deadline was lost. Fix (a) bounds the heap by maxProcs.
    - (3) The unlocked checkTimers on the BSP.
  - **NOT YET CONFIRMED by a run**: the build with (a)+(b)+(c)+(d) plus the LU dedup (m1d) was killed by the wind-down. The selftest of L alone (with b, c, d but without a) passed soak and irqstorm.
- **claim:L:2 irqstorm (smp1) and claim:LU:0**:
  - Fail only with P (ACPI service) in the candidate; minus-P passes both. In the full candidate the boot stalls inside P's ACPI bring-up under the 45 kHz PIT storm, before "service ready", with 0 ring-3 preemptions.
  - P was also rejected in wave 7 (claim:P:1).
  - Fix (c) is aimed at the "always a due deadline → ring 3 never dispatched" mode. Whether P itself also stalls under the storm is P's to check.
- **os-kvm-smp1/smp4/mdai-smp4**: registered known failures under L.
  - The STAR fix works: no #GP, and dots continue.
  - They failed only on `hello=0` because "[SCHED] isolated proc preempted" lines split the hello line. Fix (d). Unregister them once they pass.

## Unsubmitted work
In handoff/L/overlay/ (see its NOTES.txt). It is NEVER COMPILED and never booted.
- Multi-proc ring-3 **set 2**: fault kill + page reclaim, and PML4[0] supervisor-only in the user page table.
- **Hardening**: NX, SMEP, SMAP; ELF flags honoured (W^X).
- **Set 3**: umSpawnElf from a page buffer with ring handles; syscalls 0x62/0x63; echo test.
- Patch scripts in handoff/L/scripts/:
  - set2_patch.py, set3h_patch.py, set3r_patch.py
  - plus the wave-7 fixes: midline, dueskip, timerdedup
- Blob generator: gen_r3_blobs.py, hand-assembled ring-3 ELFs: xmm checker, counter, fault, ring echo.

## Next steps, in order
1. Let the next wave gate L, LU, LX and LM.
   - If claim:L:3 still fails, build the chain and run soak at SMP=4 with the QEMU monitor (scripts/monpoke.py: `info registers -a`).
   - Check whether all CPUs are in the idle HLT. If they are, dump the timer heap and procWakeDeadline for the sleeping host pid.
2. When L lands, ask R to unregister the os-kvm known failures (they should pass with fix d).
3. Set 2: re-apply set2_patch.py onto the landed LM, build, and run test_os_r3_fault.sh at SMP 1 and 4. Submit with --after LM.
4. Hardening (set3h_patch.py): test under KVM `-cpu host` (B_KVM=1, `sg kvm`) to cover the SMEP/SMAP claim, plus test_os_r3_fault with kinds 7 and 8.
5. Set 3 (set3r_patch.py): run test_os_r3_ring.sh. Send M the gstIsoBlock/gstExitHook hunks: ipc.fs Literals at gstBase+560/568, and processExit calling the hook before gcRunAllCleaners. That way a host killed some other way also reclaims its ICB; set 2 already reclaims on the fault path.
6. Scheduler steps 1–2:
   - per-CPU ready queues
   - delete the YIELDING loops (M says PROC_YIELDING is never set any more)
   - priority classes with a starvation guard
   - preempt step behind opt/fsc/preempt
7. Smaller items:
   - schedRing3Cpu / isrWakeSetRing3Cpu are a single global and need to be per-CPU (latency only).
   - Re-arm the one-shot when it fires in kernel mode during a dispatch.
   - Remove putcHook after J's set B (J will do it, together with per-proc line buffers; agreed, --after L).

## Agreements with other tracks
- **N2**: virtio-net becomes vnet.fs with `vnetBoot ()` in kernel.fs. Use isrEmitWakeStub from L. No PID-0 allocation after kernelHeapFreeze.
- **J**: per-proc line-atomic console buffers in base.fs/proc.fs, --after L.
- **M**: moved its proc.fs block above procHeapLine to avoid the merge conflict. delaySleepCode is done in LM.
- **H**: hvBoot () hook in kernel.fs before "// --- Crash tests" (approved).
- **G4**: gkTestBoot () after gtBoot () (approved).

## External inputs
None. QEMU and OVMF are the stock ones from the harness. KVM tests use the local devt host via `sg kvm`, or R's mdai pool.

## Tools (handoff/L/scripts/)
- cfg.sh / runhw.sh: run a prebuilt EFI under the fake-GPU harness. Env: SMP, MACHINE, USB, EXTRA_QEMU, TIMEOUT.
- build-ov.sh: OVDIR=<overlay> builds an EFI from the tree plus the overlay, via scripts/os_files.sh.
- monpoke.py: QEMU monitor register dump after a delay.

## Dependents
- J's set B (compositor; handoff/J) must go --after L. Its GPU proc stalled under the old 20 ms ring-3 time slice, and L's 2 ms / 500 µs quantum is what fixes it (J-b-comp7 passed with L applied).
- N2, J2 and H are also waiting on L landing.
