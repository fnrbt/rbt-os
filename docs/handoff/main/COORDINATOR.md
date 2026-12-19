# Coordinator handoff (main): wind-down 2026-12-16 ~11:45

The project is run by one coordinator ("main") and about 34 parallel track agents.
- **Merge queue:** tools/wave/w. Every set gets a selftest first (`w selftest` → `w submit`). Waves gate batches, attribute failures and land passing sets with one commit per wave.
- **Builds and VMs:** shared through tools/build/b.
- **Per-track state:** docs/handoff/<TRACK>.md. Unlanded sets are in docs/handoff/<TRACK>/sets/; unsubmitted work is in docs/handoff/<TRACK>/overlay/.
- **Coordinator memory:** docs/handoff/main/memory/.

## User's standing instructions (all still in force; the earlier list in git history also still applies)

### Fidelity and bugs
- Emulated devices "do what the real hardware does, as judged by linux driver acceptance". Work within Linux or patch Linux.
- Own every OS or compiler bug you find, and keep working.

### OS model
- [Service blocks and authority](../../../os/ARCHITECTURE.md) is the design contract. No ambient authority: wire dependencies explicitly, keep state per instance, and preserve protocols through multiplexers. The kernel bootstraps the graph, not a global registry.
- Correct implicit authority on every changed path, including callers, recovery and test wiring. Require denial and cross-instance isolation checks, not just successful I/O.
- Separate processes, each with a small GC heap. GC heaps hold data structures only.
- Bulk data lives out of the heap, in refcounted buffers passed through rings.
- Processes talk only by message passing: no callbacks, no addresses across processes.

### Scope and devices
- Every device class has two dissimilar devices.
- Scope: IPU6 out, HDCP 2.2 held, USB webcams in.
- Wi-Fi on both chips; Bluetooth; DG2.
- 3D plus an accelerated compositor.
- A hypervisor running Linux guests.
- A desktop on stock QEMU.
- Recording: four separate H.264 encoder backends (Intel, AMD, CPU stand-in, QEMU), with no fallback between them. The OS cooperates with the harness so ffmpeg can run outside the OS.
- AMD: Vega (Raven/Renoir), with HLE firmware. Reverse engineering is STOPPED; lean on behavioural testing against the Linux oracle.

### rbt-compiler migration
- **Priority:** it takes precedence over all other OS work (user: "ok re rc's plan. can take precedence over all os work").
- **Branches:** ../rbt-compiler is writable only on branch fsc-os and its per-stream branches (fsc-os-wN, rb8*).
  - Every merge to rbt master needs the user's approval. Never push; never run .forge/publish-nuget.
  - Changes must be general, because rbt is also the JIT engine of a browser (JS/wasm).
  - Skip the JS build; keep test-native green.
- **No fsc dialect** (user, verbatim):
  - "we should not have an fsc dialect"
  - "in normal processes pointers are 32 bits"
- **Port principles** (user, verbatim):
  - "1) abstract hardware details, 2) don't assume compiler/runtime knowledge, 3) use f# units"
  - "make sure the port fixes things the right way so we don't have to do big ports/refactors like this in the future"

### Process
- Commit continuously through the merge queue.
- No /tmp; use the scratchpad. Never test GUI on the user's display (:1).
- **mdai:** stopped at 09:00 today. No further use without asking the user.
- Nothing goes upstream without approval (QEMU drafts stay unposted). No pushes or history rewrites.
- Firmware blobs are never committed.

## Rulings made today (keep them)
- **Lengths:** process-level mem takes `int<bytes>`. Kernel bulk ops may take `int64<bytes>`, as separate functions: RC.30 adds kCopy/kZero (int) and kCopyL/kZeroL (int64).
- **ivshmem roles:** identified by a magic number at BAR2 offset 0, never by size (size is only a prefilter).
  - Fake GPU magic: "FSGP". QEMU encoder magic: "FSCQENC1".
  - Probes map BAR2 through barWithMappingMem.
- **Layer map calls:**
  - never return attributes other than those requested;
  - split 2M/1G pages when the caching type differs;
  - after SMP is up, any change to a present mapping goes through the TLB shootdown hook, or the kernel panics. RC.29 implements this; Z does the IPI shootdown.
- **Panic/console UART:** named once, in hw.fs (RB3.9). rt.fs knows no port numbers.
- **Scratch memory:** gets its own pages from the page allocator (RB3.8), never taken from the stack.
- **Driver state:** per-proc driver state is a record allocated in the proc's own heap and passed down. No module-level mutable arrays reached from a spawn root. This is the igc pilot (RB6 handoff).
- **Selftests and VM runs:** no outer `timeout` wrapper around w selftest, b run or b vm, because queue time counts against it.
- **Helper timers:** a host helper's timer starts after `b vm hold`.
- **deqp skip list (G5):** a ratchet on both the entry count (5) and the expanded case count (262), and it can only shrink.
  - The model logs gaps (HWLINT) and completes the batch rather than hanging.
  - MSAA must be implemented; skipping it is temporary.
- **Foreign processes:** dry-run first, list the targets, tell the owners. Never signal agents' children to reorder the queue.

## State at wind-down
- **Master:** e801f8b (wave 1216-103245). It landed 24 sets:
  - L, P, T, Tb, R5;
  - RC.8–RC.21 (layer v1 part 1: units, raw, addr, time, hw, dev, lints);
  - RB5, RB7, RB7.4, RB7.5, RB7.7, RB7.8, RB7.9.
- **Earlier today:** 31c8b3b (KM: the fsc OS compile dropped from ~17 GB to ~0.75 GB; KU: units of measure).
- **Wave 1216-111229** was running at wind-down. R's handoff says whether it landed or was stopped.
- **Queue:** ~172 sets pending. R exports them to docs/handoff/<TRACK>/sets/.
- **Build/merge tooling (R):** many fixes today (see R.md):
  - memory: 20 GB → 8 GB;
  - NOT RUN verdicts;
  - junk-file guard;
  - selftest passes that survive replaced dependencies;
  - silent files.txt mis-merge fixed (0cd1803);
  - PE_PAR 4.

### Open problems, highest priority first
1. **VM admission stalled at 11:40:** only 2 qemu running, load 9/18, 21 GB free, while prio-1 runs had waited 30–55 minutes. Cause unknown (R).
2. **LU's USB HID stall (L), which blocks the QEMU desktop:** one HID endpoint (kbd or mouse) stops for good while the other keeps working.
   - **Ruled out:** console logic, the input layer, the event ring/ERDP, slow re-arm (QEMU queues 16 keys), doorbell ordering (audited).
   - **Prepared:** a debug image with QEMU xhci/hid traces and XDBG, plus an A/B run without icount.
3. **rbt port chain:** RC.22 (the int<bytes> offsets flag day) is re-cut and composes. The 12 driver sets held on it chain by label.
   - **Next:** RC.28–RC.33 (scratch, unmap/guard, spinlocks, CAS, pin bumps to rbt 11503d06).
   - **Then:** RB3.6/3.10/3.12, RB8's pci.fs steps 2/3 and irqWaitAlloc, M7a (ipc.fs onto the layer), and Z's TLB shootdown/IST.
   - **After that:** the igc pilot port (fresh agent; brief in the RB6 handoff).
4. **Multi harness:** RTCs must run on clock=vm under icount. R6 is pending; AP and BT have hook-local copies.
5. **AV:** the amdgpu rebind fails its KIQ ring test (first bind passes). Fault/DMA logging run r6 is pending.

## Caution for whoever resumes
- Read docs/handoff/README.md, then each track's .md. Resubmit exported sets with the same --after chain.
- Many sets passed a selftest but have never been gated together. Expect rebases.
- After RC.33 (rbt 11503d06), bare [<NoAlloc>] bodies are really checked. Any OS code that relied on the old hole will fail its NoAlloc claim.
- T.2's OS compile took 35 minutes on a pre-KM tree. Make sure compiles use the current fsc.

## Wind-down reports (urgent items from tracks)
- G2: all work is in pending sets G2, G2.2 and G2.3. The ADL-S waitboost tests stay excluded until G3's spinner race is fixed.
- I: four pending sets, all with selftest PASS. The -smp 4 claim set is NOT selftested; it is in I/overlay.
- C: the pending C.3/1216-062710 and C.4/1216-070842 no longer compile on RC.22. The replacement is in C/overlay; it compiles and test_crypto_k passes, but the boot selftest never ran. After C/1216-041002 lands, ping RB2 to resync the rbt crypto pack.
- G7: the ADL-P matrix never ran (it was killed in the VM queue). All code is in the pending G7 and G7.2 sets; any ADL-P fix goes in as G7.3.
- G3: G3d, G3e, G3g and G3h are pending and selftested. The overlay holds G3f (withdrawn) and MTL MI_UPDATE_GTT (diffs only, not built; it needs G6 and B5–B7).
- RB6: RB6, RB6.hb, RB6.hb.2 and RB6.hb.3 are queued with selftest PASS. The igc pilot brief is RB6/HANDOFF-igc-pilot.txt.
- G1: pending G1/1216-101632 and G1.2/1216-053051. G1.2 has not been preflighted against the replaced G1 since 04:27; regenerate its patch if it conflicts. G1.3 (nested MST) is held on an intermittent nested-hub replug teardown; see G1.md.
- I: I3 needs LS (L's sync fix) to work at -smp 4, or the driver deadlocks. LS: check whether it landed.
- C: the typed crypto wrappers' length arguments should become int<bytes>. That changes wpa.fs's API, so do it as one set coordinated with WF.
- B: pending B4, B4.2, B5, B6, B7, B7.2 and B7.3. B7.4 (the MTL master-unit IRQ fix; without it every MTL GuC H2G that needs a reply times out) is unsubmitted, with no selftest or Linux run; Core passes 911/0. It is in B/overlay.
- G3: G3d fixes the ADL-S waitboost hang (preempted context save no longer overwrites the ring tail). Once it lands, re-enable G2's excluded waitboost tests. Open: i915_hangman@engine-engine-hang fails when run alone.
- BT: pending BT/1216-051043 and BT.2/1216-080959. The harness and MT7922 fixes (step watchdog, clock=vm, SSP/LE on, 0xfd98) are in BT/overlay; they build but were never run end-to-end.
- AV: pending AV/1216-043818. AV.2 (first-bind claim; the r5n run with AMD_REBIND=0 passed) is ready in AV/overlay but was never selftested. The rebind KIQ bug is open; the evidence is in AV.md.
- G4: G4/1215-033110 needs a fresh 'w selftest G4' (no timeout wrapper) and then 'submit --replace', or the prune may drop it. The combined DG2 G4h is unsubmitted in G4/overlay (513/513). It includes two Gfx12.0 SWSB scheduler soundness fixes that affect the current OS kernels, so land it early. Kernels 8–12 are in G4/overlay-ov4. The .gkp samples are regenerated with 'Gpu.dll pack'.
- AP: AP, AP2 and AP2.2 are pending. AP2.3 (amd_pmc, rtc clock=vm, residency verdict) is in AP/overlay; its fixes are untested.
- M: resubmit M2, M3 and M4 with --replace from M/overlay (the OVMF path fix). M2 is on CULPRIT hold until then. M7a (ipc.fs onto layer v1, cleaners into rt.fs) compiles, but its boot test after the module-init #PF fix never ran.
- P: P/1216-025317 landed. P.2 (ACPI proc yield fix plus SCI ISR IOREGSEL save/restore) is unsubmitted and not VM-tested; it is in P/p2-fix-only. It may relate to L's LU HID stall, but that is unproven.
- WF: WPA3-SAE (H2E, PMF/IGTK) passed on AX211; the MT7922 WPA3 run never ran. Pending: WF1, WF2 and WFk. Unsubmitted in WF/overlay: the int32 port set, the supplicant wpa.fs and wifi_fw.sh.
- RB3: RB3.6 (guard pages, after RC.29), RB3.10 (base.fs port, after Z.7 and RC.33; no fsc efi build or boot yet) and RB3.12 (putS NoAlloc, after RB3.10 and RC.33) are unsubmitted, in RB3/overlay.
- K (URGENT, gate-breaking): RB7 landed os/rbt_prelude.fs with typeIdOf, but compiler/Int32Prelude.fs (KQ) lacks it, so int32_prelude.sh parity fails. That will fail the KQ and KB claims at the gate. KX (cpuCmpxchg64/cpuReadFlags) failed selftest for the same reason and is unsubmitted, in K/overlay. The one-line fix is in K/NOTES.txt; apply it first. Submitted today: KB/1216-111852 (rebased), KD/1216-112043, KC/1216-104420, KN/1216-105136.
- T: the pending T.2/1216-070331 is stale (written before RC.22). Replace it with overlay T.2d, --after AP2 and RC.22. Its touchpad and EC claims passed; the fch cezanne/pc leg never ran. The T.3–T.6 port overlays are saved (T.3 partly tested; T.4–T.6 compile-only). The Tdbg findings on L's HID stall are in T.md.
- P: P.3 (processor objects, @CST/@PSS) is stacked on P.2 in P/overlay; its boot comparison never ran. int32-draft/ is reference only: redo it on layer v1.
- T.md: I appended a correction. Its claim that L's HID stall was caused by single in-flight transfers is wrong (the 4-in-flight fix failed); see L.md.

## Wave 1216-111229 (ended 11:40, landed NOTHING) and 1216-114008 (efi build failed 0/114, bisecting at wind-down)
- 111229's bisect named RB4.2, V6, RB4 and KV as culprits, but the green sets together still failed. It REJECTED several sets as "unattributable together", so they are no longer pending:
  - RC.22/1216-103716, RC.7 and RC.17. No RC claim failed; the failing items were N2:3, RB3:0, RB7.6:0, host-paths and keeps. Every set chained on RC.22 is deferred until RC.22 is resubmitted from RC/rejected-sets/. THIS IS THE FIRST THING TO REDO.
  - L's LS (unattributable) and LU (conflict). Overlays are in L/overlay.
  - W, W.2 and W.3 (collateral and cascade). Overlays are in W/overlay, plus W.4, which was never submitted; BT waits on W.4.
- Wave 114008's efi build failure is the first thing to investigate on the next host: one of its sets breaks the OS build.
- RC: RC.29 (passed 4/5 claims) and the RC.33 resubmit that runs all rbt NoAlloc claims (6/7) were killed waiting for VMs. Both are in RC/overlay.
- RB8: RB8.pb (procBlock fast path plus spawn race fix) and RB8.s2 (pci.fs ACPI) built and passed lint, but their selftests were killed. They are in RB8/overlay.
- RB2: the rbt work is merged into fsc-os at 11503d06. RB2 and RB2.2 are pending.
- J2: the pending J2d..J2f.5 predate RC.22. The retyped fold (sets 4+6+7+10, EFI builds, not VM-tested) is in J2/overlay, to go in as J2f.5 --replace after J's new Ji. J2, J2b and J2c were resubmitted at 10:46 with fresh passes.
- L: the HID stall is unresolved. The debug plan and tooling are in L/overlay/dbg-hidstall. LY is still pending.
- R: the VM admission stall is not fixed (suspects are in R.md). The selftest cap of 20 is likely safe. The rbt-lane-by-track b patch is written but not installed. R6 (clock=vm) is unsubmitted.
- Note: `b vm CMD` runs CMD as a VM; there is no `b vm status` command.
- Z: the pending Z.3, Z.5 and Z.7 predate RC.22; replace them with the retypes in Z/overlay/r22. The TLB shootdown set (overlay/tlb) builds, but its smp4 boot fails: the AP takes a #UD at the first byte of the stub on the first IPI. The cause is unknown. The IST set (overlay/ist) is written but not built.
- A: every pending A set with an analog claim fails on the >108-byte QMP socket path. The fix is in A/overlay/A-sockfix (resubmit A --after Q3 --replace, or use ${DEV_SOCK_DIR:-$DEV_DIR} after R5). The A5/A6/A7 RC.22 retypes are not compiled. The OS UAC2 driver was never compiled.
- J2: decide whether J2f.2–J2f.4 also need redoing for RC.22.
- W: W.4 was never submitted. Tell BT that W.4 has no id; BT's OS driver waits on it.
- RC: next steps, in order: check the failing items, resubmit RC.7, RC.17 and RC.22, submit RC.29, resubmit RC.33 with all rbt claims, then RC.31 after KX.
- G5: pending G5h → G5 → G5.2. G5.3 (skip ratchet), G5.4 (gap lint + complete) and G5.5 are in G5/unsubmitted. ASTC, SO and G5.4 compile but are not VM-tested. Rebuild deqp with build-deqp.sh.
- J: the pending Ji/1216-060748 no longer compiles after RC.22. Its retyped replacement (overlay set 1, --after RC.22,JB) builds; rerun its selftest first. C1's golden PNGs were not copied; they are in the repo's .cache/J-c1s/ref-final/.
- N2: set 5 (N2/1216-102300) was REJECTED in 111229. Its smp4 fault test's link wait is too short under load (the link came up just after the deadline; lost=0). Fix the wait in ndtest.fs, then resubmit from N2/overlay. I/1216-104639 and I3 are blocked on it. N2.2/1216-053208 is stale; replace it with the set-6 overlay. N2.4 is pending.
- Q (URGENT): Q3 was REJECTED collectively in 111229, although its own claims passed. It needs a plain resubmit (from Q/Q3-overlay) because Q4, A*, Q5, Q5.2, AP2* and T.2 are chained behind it. Do this right after RC.22. The FADT LOW_POWER_S0 knob for AP is unsubmitted in Q/overlay; it builds but is untested.
- H: H/1216-103345 (after L) and H.2/1216-094115 are pending. h3_strings is unsubmitted (after H.2 and RB7.7), never built or tested. The 2-vCPU stall is open; the evidence is in H.md.

## Resubmit order on the next host (main's suggestion)
1. Diagnose wave 114008's efi build break, using the bisect result in R.md or the .cache/wave records.
2. Resubmit RC.7, RC.17, RC.22, Q3, V6, W, LS and LU (all rejected collateral), and N2 set 5 after its link-wait fix.
3. Apply K's one-line Int32Prelude typeIdOf fix and submit KX; this unblocks KQ, KB and RC.31.
4. Make the per-track RC.22 replacements: Ji, Z.3/5/7, J2f.5, A5–A7, T.2d, WF's port.
5. Release M2's culprit hold by resubmitting M2, M3 and M4.
6. Fix the VM admission stall (R.md) before running big parallel selftests again.
- V (URGENT): V6/1216-043551 was REJECTED (collateral). V6a, V10, V11, V13 and V8 chain on it; resubmit it from V/overlay/V6-rejected along with RC.22/Q3. V3 and V4 were resubmitted with passes. V8 (smp4 FAIL, no serial log), V11 and V13 are untested, in V/overlay.
- E: E2 has no verdict. Selftest #4 built the OS, then enc_host.sh failed (memCopy undefined in the host harness); the fix is in E/overlay/E2/enc_host_pre.fsx, untested. Submit E2 with --patch overlay/E2/files_enc_sw.patch (see NOTES.txt). The videos were not copied; they are in the scratchpad's showcase/.
