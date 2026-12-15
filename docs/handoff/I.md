# Track I handoff: Intel I226 (igc) - emulated NIC model + fsc OS driver

## What I own
- fakenic/ (except fakenic/rtl8125/, fakenic/NativeRtl8125/, fakenic/multi/nic2/ = N2):
  Core/Igc.fs (I226-V model: MAC/PHY/NVM, 4 RX/TX queues, adv. descriptors,
  RSS/Toeplitz, RX/TX checksum offload, TSO/USO, MSI-X/MSI/INTx, EITR, PTP,
  EEE, link flap via QEMU set_link, --hw-lint), Native/ (NativeAOT .so for
  fsc-pci-model), regs/igc_regs.fs (shared by model + OS driver),
  harness/ (run_igc.sh Linux oracle, igc_guest.sh, igc_verdict.py, bulk_peer.py,
  os_soak.sh, matrix.sh), multi/nic/ (multi.sh hook host.sh + os_gate.sh).
- os/igc.fs (fsc OS I225/I226 driver proc), igc parts of os/files.txt and the
  igcBoot() line in os/kernel.fs. os/ioapic.fs (IOAPIC helpers incl.
  ioapicRouteGsi; moved out of xhci.fs with L's agreement).

## Landed
- I/1214-214540-2574613 (wave 1, baseline 135937b5): OS igc driver + igc_test
  client, os_soak.sh, bulk_peer, os_gate.sh claim.
- I/1214-224036-3191105 (baseline acb75bf0): os/files.txt entries, igcBoot in
  kernel.fs, os/ioapic.fs, INTx via ACPI _PRT (P's pciIrqRoute) + IOAPIC.
- I/1215-012122-955046 (baseline bb5b6789): ring-only process model (M's
  cross-process audit: no shared globals; driver proc probes/inits itself),
  documented ack-before-drain/unmask-after ordering, lost-interrupt watchdog
  (IRQ-only RX drain, 100 ms deadline tick, two-tick confirm -> warn/count/
  service), fault knob fw_cfg opt/fsc/igc_fault=1.

## Pending (exported by R)
- I/1215-033317-2239686, --after N2/1215-015455-1269106 (N2 set 2: netdev v3 +
  rtl8125 + ndtest). igc on netdev v3: driver owns tx/rx/ctl/evt rings,
  ndDrvRegister right after MAC read, ndDrvLink, ndDrvStats(+lost), ctl ops
  stats/promisc/mcadd/mtu; deletes os/igc_test.fs (REMOVES I:...; ndtest is the
  client); nic hook checks [ND<n>:igc] lines + NIC_FAULT=1 mode; os_gate/os_soak
  use fw_cfg nd_port_igc / nd_soak. files.txt sent as --patch on N2's version.
  Claims: `bash fakenic/multi/nic/os_gate.sh` and
  `env NIC_FAULT=1 harness/multi/multi.sh --mode os --machine q35 nic`.
  Verified on shared+N2+this: q35/pc -smp1/-smp4 [ND] ALL PASS lost=0; fault
  mode lost=1 TEST FAIL, transfer intact; 120 s pc soak with 2 flaps PASS;
  w selftest both claims PASS (rebased on bb5b6789; diff is netdev-only).
  If N2 set 2 is rejected, this set must be re-chained/rebased.

## Unsubmitted work
- handoff/I/overlay/ (see NOTES.txt): model offload counters in Summary()
  (tso/txcsum/rxcsum/rxhash/rxq). Not built, not tested.

## Open bugs / notes
- None known open in igc. Past false alarms ruled out: pc -smp 4 "failures"
  were (a) my scratch runner matching the "[PANIC] area=" boot info line,
  (b) an ESP pruned mid-run. M's AP-yield fix landed (f1eceae3).
- multi.sh pins -smp 1; -smp 4 coverage only via scratch os_smp.sh
  (handoff/I/scripts). Worth a repo-side SMP knob in multi.sh.
- N2's ndtest.fs keeps a kernel-heap module array (ntGwMac); N2 removes it in
  set 5 (netsvc stack proc).

## Next steps (in order) - hardware offloads end-to-end (coordinator task)
API agreed with N2 (goes into N2 set 5, netdev.fs only): ndCapRss=512;
NdRegisterMsg appends rxQueues (ndRegisterBytes 64; ndDrvRegisterQ);
ndTsoBufBytes=65536+32; TSO: ndfTxTso + MSS in aux + mandatory l3/l4 offsets
at +12, L4 field = pseudo-header sum WITHOUT length (non-TSO keeps WITH),
PSH/FIN last segment only, CWR first only; ndCtlFeatures=6 (arg = enabled cap
mask, driver replies STATS); NdStatsMsg appends tsoSegs rxHashed rxCsumOk
features (ndStatsBytes 40; ndDrvStatsX); perf line
"[ND<n>:<kind>] perf offload=off|on tx_mbps=X rx_mbps=Y". Readers check buf
length before reading appended fields. Chain igc --after N2 set 5.
1. Model side, judged by Linux: land the Summary counters (overlay); add guest
   tests to fakenic/harness/igc_guest.sh: `offload` (ethtool -k dump; -K
   tx/rx/tso/sg/gso/gro/rxhash off -> sha-checked bulk + iperf3 both ways ->
   on again -> iperf3; ethtool -k must show each state) and `rss` (SMP>=2,
   iperf3 -P 4 -R; ethtool -S rx_queue_N_packets on >=2 queues; ethtool -x;
   ethtool -n rx-flow-hash tcp4; per-vector /proc/interrupts); judge in
   igc_verdict.py (+ model summary tso>0 with tso on, ==0 with off; rxhash>0;
   rxq spread; strict dmesg; lint=0). Use run_igc.sh (has SMP; multi pins 1).
2. iperf3 for guest + host server: pin debs via `apt-get download` into their
   own fresh dir and verify sha256 (pattern: fakegpu/igt/build.sh), e.g. a
   fakenic/harness/get_iperf3.sh. Ubuntu resolute 3.20-2:
     iperf3_3.20-2_amd64.deb      d250f399e089044b44b6bea8a773c8be04af3bdfbe69d4ca92c46bba0a08e6f8
     libiperf0_3.20-2_amd64.deb   177daa30cb8b3d70646298c054355914cd9775c0249719d4abdded4f6aae51ae
     libsctp1_1.0.21+dfsg-1build2_amd64.deb 92924c463cf0e6630b1e9fd3969d45b21558f7ecbf0c9ef12c80523669f8a271
   (+ host libssl3/libcrypto3 via ldd). Claims cannot depend on scratch files.
3. OS igc driver: announce caps TSO4 + RSS; TX TSO path (context descriptor
   with MSS/L4LEN, TSE, PAYLEN; split >per-descriptor buffers), RSS: MRQC +
   RSSRK + RETA over 4 queues, per-queue MSI-X vectors serviced by the driver
   proc, RX hash -> ndfRxHash/+16; ndCtlFeatures toggles RXCSUM/MRQC; stats
   via ndDrvStatsX. Model has the hardware side already (TSO, RSS, csum).
4. Measure OS throughput before/after with ndtest's perf line (offload=off vs
   on), q35+pc, -smp 1 and 4; keep the lost-interrupt watchdog at lost=0.
5. N2 does rtl8125 + stack side (TSO coalescing, SW RX csum when no flags).

## External inputs
- Linux kernel for the oracle: host 7.0.0-48-generic (igc.ko from
  /lib/modules); ethtool from host /usr/sbin.
- iperf3 debs above (not yet in the repo).
- No firmware, no mdai usage by track I.
