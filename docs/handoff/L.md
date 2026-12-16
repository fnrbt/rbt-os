# Track L (OS core): handoff (2026-12-16 wind-down)

## What L owns
- os/: base, pci, page, proc (apart from M's spawn/heap parts), kernel (init order), net, tcp,
  xhci (USB host + HID + PS/2; W owns the usbCls* code in it), blk, vmx (now H's rewrite), ap
  (SMP schedulers), virtio (V ports it), jfs, user_blobs, user/hello.c.
  usermode.fs: still L's subsystem, but its int32/layer port belongs to RB8.
- Subsystems: scheduler (BSP loop kernel.fs, AP loop ap.fs, sync/syncBlock + timer heap + idle HLT
  in proc.fs), ring-3 isolated procs (GDT/TSS/SYSCALL, LAPIC preemption, FXSAVE/XSAVE, ICBs),
  console, USB HID input path into T's input.fs rings.

## Landed today
- **La = L/1216-052705-1238971** (wave 1216-103245, baseline 57ea37a775fdf1c4).
  - Ring-3 #GP(0x18) fix: STAR[63:48]=0x13 (AMD SYSRET does not force SS.RPL).
  - Timer re-arm.
  - umQuantumCut and schedIdleHalt both 0.

## Pending sets (R exports them)
- **LY/1216-063829-4051722**, --after L (landed). Sync fairness: after 64 immediate sync returns in a
  row, a proc yield_s once, and a blocking sync resets the count. PID 0 is excluded.
  - Claim: scripts/test_os_sync_fair.sh. fw_cfg opt/fsc/synchog, a hog proc plus a 10 ms sleeper on
    -smp 1, hooked from irqStormStart in ap.fs.
  - Selftest PASS: hog syncs=319, victim ran 3 rounds. Negative control without the fix: "FAIL: victim starved".

## Rejected today (not pending; overlays saved)
- **LS/1216-035554-4002183**: REJECTED "unattributable together". The failing claims were N2:3, RB3:0
  and RB7.6:0, not LS's own. LS's own claim had passed in selftest.
  - Content: a sync/Wrap self-deadlock fix. syncBlock's re-check under schedLock now only calls
    evtReady; trySync runs after the unlock.
  - Also a spinlock self-deadlock detector: per-CPU held-lock records; it panics with the call chain.
  - Overlay: handoff/L/overlay/LS. Resubmit after a `w rebase`. LU's base.fs already carries LS's version.
- **LU/1216-054257-1893932**: REJECTED (os/kernel.fs 3-way conflict). Superseded by handoff/L/overlay/LU.
  That overlay is unsubmitted: its selftest FAILED, see open bug #1.

## Unsubmitted work
All of it is in handoff/L/overlay/<name>/ with repo-relative paths; NOTES.txt there gives the state of each.
- **LU**: HID through input.fs, console commands merged with P, the 4-deep HID queue, and the injector fix.
  Builds. Selftest FAILS (bug #1).
- **LZ**: xhci conLineIs on RB7.7's rt_str. 3 lines, --after LU,RB7.7. Never tested cleanly.
- **Lb**: a held draft, a quantum/idle-halt experiment. Untested.
- **xhci-port-draft**: int32 port draft of xhci.fs. Redo it on RC layer v1 (REDO_NOTES.txt).
- **dbg-hidstall**: the debug patch, build script and run script for bug #1. Built, never run.
- **LM-chain-1215**: yesterday's multi-proc ring-3 sets 2 and 3 plus hardening. They have never compiled;
  see that folder's own NOTES.txt. Patch scripts are in handoff/L/scripts/.

## Open bug #1 (TOP OPEN OS BUG): USB HID endpoint stops for good under load
Symptom (claim scripts/test_os_usb_input.sh, L+LS+P+T+LY+LU, -smp 1, -icount shift=1,sleep=off):
- The QEMU monitor injects `sendkey` for h,e,l,p,ret then k,e,y,s,ret, at 0.3 s per command. It then
  runs mouse_move 10 5, mouse_button 1 and mouse_button 0.
- One HID device stops delivering for the rest of the run. Before today the same claim passed once,
  at 05:34, under lighter host load.

Evidence:
1. T's debug run, old single-TD LU. Log: scratchpad/trackT/dbglog2/fsc-fakegpu-vfio-qemu.log.
   - The console's input ring holds 21 events, all read: 17 KEY, 2 REL, 2 BTN. No ring drops.
   - "help"+ret arrived complete. "keys"+ret lost its last 3 events (s up, ret down, ret up) and
     the keyboard never recovered.
   - The MOUSE events came AFTER the stall and were delivered.
   - [LAT] wake under ring-3 load: median 83 ms, worst 359 ms.
2. LU selftest with the 4-deep queue (usbHidDepth=4), selftest-LU-1216-103401, L+LS+P+T+LY+LU.
   Logs: .cache/wave/waves/selftest-LU-1216-103401/selftest/ (kept 24 h).
   - The keyboard was complete ("[CON] $ keys", then the trace turned on).
   - The MOUSE then delivered nothing until the timeout (qemu rc=124).
   - So whichever device stalls, the other keeps working. Both share the same event ring, drain
     loop and driver proc.

Ruled out:
- "QEMU merges press and release when the guest re-arms slowly". That was my first theory and it was
  WRONG. QEMU hw/input/hid.c queues 16 keycodes and hid_keyboard_poll returns one per poll.
  hid_kbd_queue_full drops only past 16, about 2.4 s without a poll at this typing rate. The 4-deep
  queue did not fix it either; it only moved the stall to the mouse.
- Event ring, ERDP or interrupt loss: the other device's events keep arriving through the same ring.
  The driver also drains every 20 ms whether or not an interrupt comes (usbDrvLoop).
- Consumer side: input.fs rings are empty with waiters registered. inputSrcProc is the single
  consumer of usbHidRing and polls every 10 ms. usbHidLost is the only drop counter and was never
  seen to grow, though it is not printed. Check it in the debug run.
- Re-queue audit, at main's request:
  - xhciTrPut writes param/status, does an mfence, then writes control with the cycle bit last.
  - xhciRingDoorbell does an mfence, then writes DB[slot] = DCI. Every HID re-queue rings the doorbell
    right after the put.
  - Re-queue happens only inside that endpoint's own completion handler, so none happens while a
    completion is pending.
  - The Link TRB at index 63 is written before the doorbell.
- Sync waiters swallowing HID events: xhciControlXfer and xhciBulkWait set xWaitSlot/xWaitEp, and
  xhciIsMyEvent matches slot+endpoint. The only waiter with xWaitSlot=0 is in usbKbdPoll/usbMousePoll,
  which are dead code with no callers.

Still open, with suspects:
- (a) xhciDispatchAsync silently DROPS a transfer event when usbHidArmed.[slot]=0 or the DCI doesn't
  match. A dropped HID completion means the endpoint is never re-armed and stalls forever. This fits.
  Find which path zeroes armed, or delivers an event for a slot/DCI that doesn't match.
- (b) QEMU's xhci interrupt-IN retry path (hw/usb/hcd-xhci.c xhci_kick_epctx, retry branch):
  - The retry is timed on QEMU_CLOCK_VIRTUAL via mfindex_kick/kick_timer.
  - xhci_kick_ep returns without doing anything if kick_active.
  - The test runs under -icount shift=1,sleep=off.
  - A lost usb_wakeup, or a timer that never fires, would stall one endpoint forever.
- (c) HID client decode (usbKbdReportToInput diffs against usbKbdPrev). This would not explain the
  mouse stall.

The plan that was running when wind-down hit (both images built, neither got a VM slot):
1. Build: dbg-hidstall/xdbg_patch.py <xhci.fs> 1 on the candidate tree's xhci.fs. Depth 1 = the
   original single-TD behaviour. The other files come from the LU candidate tree; rebuild it by
   composing L+LS+P+T+LY+LU. It adds:
   - [XDBG] hid: per completion, cc, TRB pointer, report, event index.
   - [XDBG] unmatched xfer: suspect (a).
   - [XDBG] sync wait took xfer.
   - [XDBG] watch every 3 s: EP context state and dequeue pointer, our TR index and cycle, IMAN, ERDP,
     usbHidLost.
   - The [HID] client trace (usbHidTrace=1).
2. Run: dbg-hidstall/run.sh, the claim script with PRE_EFI and an injector that waits while the run is
   alive. It adds QEMU traces hid_kbd_queue_full, usb_xhci_xfer_*, usb_xhci_ep_kick and
   usb_xhci_queue_event, written to $W/qtrace.log. Read the stalled endpoint's last TRB in both the
   guest XDBG and the QEMU trace:
   - QEMU completed it but the guest reports "unmatched", or never sees it: bug in our driver.
   - QEMU shows xfer_nak/retry with no later ep_kick after the injected key: QEMU retry/wakeup bug.
   - hid_kbd_queue_full appears: starvation, with no poll for more than 2 s.
3. A/B (main's discriminator 1): the same image with ICOUNT=off (run.sh honours the env).
   - Both devices keep working: QEMU's timing under icount. The fix belongs in the harness config,
     or in a QEMU patch if it is a real QEMU bug.
   - It still stalls: the bug is ours.
4. Fix the root cause. Keep the 4-deep queue only as an addition (main's ruling) and put the finding in
   LU's --desc. Then resubmit LU with `--replace`, --after LS and LY (L, P and T have landed).
Related: P's unsubmitted P.2 (handoff/P/p2-fix-only) makes the ACPI proc yield, and fixes the SCI
ISR clobbering the IOAPIC index register. That could matter for load or IRQ delivery, but not for a
stall that lasts the rest of the run. Include P.2 in the chain when it lands.
Why it matters: the same lost-completion class would hit USB mass storage (BOT) and W's webcam.

## Other open items
- V8's smp4 failure: V suspected the procSafePoint in my sync. Check the result in
  scratchpad/trackV/runs/v8inv/out.txt.
- Lb late-wake root cause (ring-3 LAT p90 above 200 ms under ring-3 load): not found. The latdbg runs
  were dropped. Low priority.
- os-kvm known failures: once La has landed and they pass, ask R to unregister them.

## Next steps, in order
1. Bug #1 as above: debug run, then A/B, then fix, then LU resubmit (`w rebase` first).
2. Resubmit LS (rebase onto the current baseline). Then LU --after LS,LY. Then LZ --after LU,RB7.7;
   send its id to RB5.
3. xhci.fs port on RC layer v1, --after W.4 and RC.8, following xhci-port-draft/REDO_NOTES.txt.
   Then jfs (548 rows) and blk (34) once the layer and U4/M4 are in.
4. Review RB8's usermode.fs port diff when it arrives.
5. Multi-proc ring-3 sets 2 and 3 plus hardening (LM-chain-1215), on RB8's ported usermode and RB3's
   contract.

## Rulings from main to keep
- FREEZE (handoff/RBT/OS_TRACKS.txt):
  - (a) no new fsc intrinsics or prelude
  - (b) no process, GC or context-model changes
  - (c) no boot handoff changes
  - (d) no fsc object-layout poking
  - (e) no big new core features
  - (f) no new callClosure/callRaw "fake closure" stub calls, and no new ISR stubs calling F# closures
- LAYER rules (user principles): abstract hardware details; no compiler or runtime knowledge outside
  rt.fs/stubs.fs; F# units on every dimensioned number.
  - A port is DONE when: hw lint is 0; there are no certain or likely --int32-report rows; register
    blocks, DMA and time go through the layer; units are everywhere.
  - An int->int64 widening alone is rejected. No local helpers: ask RC.
- Heap rules:
  - The kernel heap is frozen after init (no PID-0 allocation after kernelHeapFreeze).
  - No proc-heap pointers in module mutables.
  - No proc calls a closure owned by another proc.
  - GC heaps hold data structures only; bulk data goes in out-of-heap ref-counted buffers.
- Wave rules:
  - Submit only via `w submit` with --test claims. Replacing a pending set needs --replace.
  - Removing lines another track landed needs "REMOVES <track>:<why>" in --desc.
  - No bare dotnet/fsc: OS compiles go through `b slot --pe`, VMs through `b run` / `b vm`.
  - The remote pool is off (user, from 09:00 12-16).
  - Never use DISPLAY=:1. Never use /tmp. Never kill other tracks' processes.
- HID fix ruling (main, 12-16): the depth-4 queue must not be the only fix. Find the lost completion,
  and put the finding in LU's description.
- fsc pitfalls:
  - no `x <- if`, no if-expression as a call argument, int literals must fit int32
  - no while inside an if-branch, no nested if/elif inside branches (extract helpers)
  - definition order matters
  - `let rec f () = ...; f ()` loops do get tail-call elimination

## External inputs
None. Stock QEMU (fakegpu/qemu build) and OVMF from the harness. KVM tests use local /dev/kvm (B_KVM=1).

## Tools
- handoff/L/scripts/: cfg.sh, runhw.sh, build-ov.sh, monpoke.py (QEMU monitor `info registers -a`),
  gen_r3_blobs.py, and the set2/set3h/set3r/midline/dueskip/timerdedup patchers.
- handoff/L/overlay/dbg-hidstall/: the bug #1 tooling.
- To build an EFI from a composed tree: copy the selftest candidate tree's os/ plus the non-os paths in
  os/files.txt, then `b slot --pe -- <fsc> --emit-pe OUT FILES` (see dbg-hidstall/build.sh).
- `scripts/run_fake_gpu_vfio_user.sh` in the shared tree may ignore QEMU_EXTRA. Lb/scripts/ has L's
  version, which honours it.

## Agreements with other tracks
- N2: vnet.fs with vnetBoot (); uses isrEmitWakeStub.
- J: per-proc line buffers, --after L. JB removed the ap.fs panic gpuDoFlush call.
- M: proc.fs blocks ordered to avoid conflicts.
- H: hvBoot () in kernel.fs. G4: gkTestBoot () after gtBoot ().
- W: owns usbCls* in xhci.fs, and adds BULK_OUT plus subclass/protocol matching in W.4. BT builds on W's
  protocol, so no xhci change is needed from L.
- T: input.fs rings. T's Tdbg dump tooling found bug #1's evidence.
