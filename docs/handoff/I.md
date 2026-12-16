# Track I handoff: Intel I226 (igc) - emulated NIC model + fsc OS driver

## What I own
- fakenic/ (except fakenic/rtl8125/, fakenic/NativeRtl8125/, fakenic/multi/nic2/ = N2):
  Core/Igc.fs (I226-V model: MAC/PHY/NVM, 4 RX/TX queues, adv. descriptors,
  RSS/Toeplitz, RX/TX checksum offload, TSO/USO, MSI-X/MSI/INTx, EITR, PTP,
  EEE, link flap via QEMU set_link, --hw-lint), Native/ (NativeAOT .so for
  fsc-pci-model), regs/igc_regs.fs (shared by model + OS driver),
  harness/ (run_igc.sh Linux oracle, igc_guest.sh, igc_verdict.py, bulk_peer.py,
  os_soak.sh, matrix.sh), multi/nic/ (multi.sh hook host.sh + os_gate.sh).
- os/igc.fs (fsc OS I225/I226 driver proc; the layer-v1 port is delegated to RB6, see below), igc parts of os/files.txt and the
  igcBoot() line in os/kernel.fs. os/ioapic.fs (IOAPIC helpers incl.
  ioapicRouteGsi; moved out of xhci.fs with L's agreement).

## Landed (earlier)
- I/1214-214540-2574613 (wave 1, baseline 135937b5): OS igc driver + igc_test
  client, os_soak.sh, bulk_peer, os_gate.sh claim.
- I/1214-224036-3191105 (baseline acb75bf0): os/files.txt entries, igcBoot in
  kernel.fs, os/ioapic.fs, INTx via ACPI _PRT (P's pciIrqRoute) + IOAPIC.
- I/1215-012122-955046 (baseline bb5b6789): ring-only process model (M's
  cross-process audit: no shared globals; driver proc probes/inits itself),
  documented ack-before-drain/unmask-after ordering, lost-interrupt watchdog
  (IRQ-only RX drain, 100 ms deadline tick, two-tick confirm -> warn/count/
  service), fault knob fw_cfg opt/fsc/igc_fault=1.

## Pending (exported by R into docs/handoff/I/sets/), chain order
1. I/1216-104639-2544034 --after N2 (N2 set 5/1216-102300-1708653). igc on netdev v3. It deletes os/igc_test.fs (REMOVES note), and os_gate.sh uses the build service's EFI instead of a private compile.
   Claims: `bash fakenic/multi/nic/os_gate.sh`, `env NIC_FAULT=1 harness/multi/multi.sh --mode os --machine q35 nic`. w selftest PASS 2026-12-16 08:47.
2. I2/1215-211311-2577831 (independent). Model offload counters in the summary line, plus Linux-judged offload/RSS guest tests. iperf3 is pinned via fakenic/harness/get_iperf3.sh.
   Claim: run_igc.sh offload/rss. Selftest PASSed (on-tx 248, on-rx 1538, off-tx 234, off-rx 832 Mbit/s).
3. I3/1216-065801-740171 --after I,N2,LS. Offloads in the OS driver:
   - TSO (context descriptor, 32 KiB chunks);
   - RSS (4 RX queues, 5 MSI-X vectors, Toeplitz/RETA/MRQC, hash at +16);
   - ndCtlFeatures / ndDrvStatsX;
   - a loopback self-test (fw_cfg opt/fsc/igc_selftest=1: 40000-byte TSO frame -> 28 segments, all checked).
   host.sh requires the selftest and msix lines. Both claims above. Selftest PASS.
4. I3.2/1216-104748-2594096 --after RC.22,I3. int32 port of os/igc.fs:
   - MmioBase/KPtr/DmaAddr and int<bytes> offsets (retype_offsets.py);
   - kRaw for idtSetEntry;
   - igcRssKey array replaced by literal RSSRK writes;
   - igcRxNextQ moved to raw words in the RX slot-map page (+2048 + q*8). See the ruling below: RB6 reverts this.
   K's fixed --int32-report (trackK/int32rep-fsc): 0 certain/likely rows for igc.fs (was 89). Claim os_gate.sh. Selftest PASS.
Landed today: none of mine. RC/RC.2-RC.5 (addr.fs) landed at 08:41, so I3.2's dependency is now only RC.22.

## Unsubmitted work
- handoff/I/overlay/ (NOTES.txt, DESC.txt) is the -smp 4 claim set. It adds fakenic/multi/nic/os_smp.sh and an os_gate.sh --smp4 flag that runs q35+pc at SMP=4 with the selftest.
  The logic passed in dev runs. Its w selftest was still queued at wind-down and was killed, so it has NOT been selftested. Submit as --next after I3.2 with --after L.
- Nothing else. trackI/wave9 was folded into I3.2 (wave10). wave6b = I3, wave4 = I, wave5 = I2.

## Handed to others
- RB6 (a5d1a78167975ff4c) owns the layer-v1 pilot port of os/igc.fs, --after I3.2 (main's assignment). Agreed with main:
  - igcProc allocates ONE small driver-state record in its own heap (rxNextQ: int[] plus any other per-proc mutable state) and passes it down;
  - the raw slot-map words for rxNextQ are removed;
  - module-level mutables stay only for scalars the kernel or ISRs must see.
  RB6 also maps igcTsc/igcWdTsc onto time.fs. The ISR stubs are class (a) (flag word + EOI, no closure calls), so no change is needed.

## Rulings to keep
- Processes interact only by rings + refcounted buf handles. No cross-proc closures. ISRs only set a WaitFlag or wake a waiter. Wraps are pure (tag only); handlers run after sync returns.
- HEAP RULE: a spawned proc never stores a pointer into its own GC heap in a module-level mutable.
- Small per-proc state lives in the proc's GC heap. Raw pages are only for bulk data, DMA or cross-proc/ISR-shared data (main, 2026-12-16).
- Port principles (LAYER_NOTICE): abstract HW (hw.fs register blocks, dma.fs, time.fs), no compiler/runtime knowledge outside rt.fs/stubs.fs, units on every dimensioned number. Don't invent local helpers before v1. An int->int64 widening alone is rejected in review.
- Port DONE = hw lint 0 + no certain/likely --int32-report rows + layer use + units.
- Freeze: no new fsc intrinsics/prelude, no process/GC/context changes, no new fake-closure stubs.
- A set that deletes another track's lines needs "REMOVES <track>:<what>" in --desc. An overlay with a stale .wave/base whose chain rewrote the file: copy it without .wave (full-file mode) and say REMOVES.

## Open bugs / notes
- Fixed via LS (pending, L's set): the -smp 4 deadlock (syncBlock ran Wraps under schedLock). If LS is dropped, I3 at -smp 4 hangs again.
- The os_gate claim used to compile its own EFI and hit the 3600 s claim timeout under load. I and I3 now use the pinned EFI.
- int32-report false positives (unit-typed scalars as GLOBAL, rdtsc CONV) were fixed by K in trackK/int32rep-fsc. Not mine.
- The igc ioapic IOREGSEL cross-CPU race is still deferred (see Deferred).

## Next steps (in order)
1. If any pending set is rejected: rebuild the chain I -> I3 -> I3.2 (overlays trackI/wave4, wave6b, wave10; copies are in R's export).
2. Selftest and submit the -smp 4 claim set (handoff/I/overlay).
3. After RB6's port lands: rerun os_gate.sh and --smp4. The driver must keep printing the selftest/msix lines.
4. Measure OS throughput offload off/on through ndtest's perf line (q35+pc, -smp 1/4) once N2 set 6 is in.
5. Buf-capability conversion (M3) after N2 set 7. The ioapic irqsave lock comes with the rbt move.

## External inputs
- Linux kernel for the oracle: host 7.0.0-48-generic (igc.ko from
  /lib/modules); ethtool from host /usr/sbin.
- iperf3 (Ubuntu resolute 3.20-2), fetched by fakenic/harness/get_iperf3.sh (set I2) with apt-get download into a fresh dir, sha256-checked:
    iperf3_3.20-2_amd64.deb      d250f399e089044b44b6bea8a773c8be04af3bdfbe69d4ca92c46bba0a08e6f8
    libiperf0_3.20-2_amd64.deb   177daa30cb8b3d70646298c054355914cd9775c0249719d4abdded4f6aae51ae
    libsctp1_1.0.21+dfsg-1build2_amd64.deb 92924c463cf0e6630b1e9fd3969d45b21558f7ecbf0c9ef12c80523669f8a271
- No firmware, no mdai usage by track I.

## Deferred (2026-12-16)
- os/ioapic.fs IOREGSEL race (from T): ioapicRead/Write write index then data with IF=1. Same-CPU ISRs are covered by convention (save/restore IOREGSEL; T.2, P do it). Still open: cross-CPU edits. Plan: an irqsave spinlock around each index+data pair, using RB2's cpu_read_flags builtin (rbt side; fsc has none, and freeze (f) bans new pushfq closure stubs). Lands as part of the rbt move, --after Z.4/1216-062127-3445500 (Z's int32 port of ioapic.fs).
- igc buf-capability conversion (M3): after N2 set 7 (ndCtlRegAck=7, ringSendBuf in netdev helpers); ringSetReader on TX/CTL, Wrap(Recv tx, bufTake), hold RX/EVT until RegAck, bufCapStrict.
- OS throughput off/on via the ND perf line: after N2 set 6.
