# Wave set N2/1215-015455-1269106

- status: PENDING (queued); never gated
- submitted: 2026-12-15 01:54:55
- base baseline: c8747ce786037d98
- --after: (none)
- files: 6 changed

## Description

N2 set 2: netdev v3 (NIC <-> stack interface, ring messages only) + OS RTL8125B driver + generic netdev test client.
- os/netdev.fs (after acpi_client.fs): buf layout (flags/aux/nd/l3l4/hash header + frame at +32), TX/RX flags and caps, [<Struct>] messages NdRegisterMsg {kind caps mtu bdf mac tx/rx/ctl/evt ring handles}, NdLinkMsg, NdStatsMsg (incl. lost interrupts). Boot: ndInit () makes the registration ring. Driver side: ndDrvRegister / ndDrvLink / ndDrvStats / ndDrvDeliver. Stack side (one proc owns all tables): ndStackEvent (registration + per-device EVT/RX), ndStackPoll, ndSend, ndControl (promisc/stats), per-device IP config, routing (ndRoute) and ARP cache. No closures or GC tables cross procs; multi-NIC from the start. Agreed with I (igc converts onto it next, --after this set) and L.
- os/rtl8125.fs (+ fakenic/regs/rtl8125_regs.fs, after tcp.fs): one driver proc for every RTL8125B. MAC/PHY OCP access, r8169-style hw init/reset, MAC from MAC0_BKP, 10..2500 advertise, 256-entry rings, TX checksum/VLAN offload, RX checksum flags, MSI-X > MSI > INTx (fw_cfg opt/fsc/rtl_irq caps the mode). IMR masked on entry and re-enabled at exit, so edge-triggered MSI can't lose a racing event. Lost-interrupt watchdog (as I's igc): RX is drained only on the interrupt path; a 100 ms tick finds work still pending since the last tick with no IRQ, counts it as lost, warns and services it. fw_cfg opt/fsc/rtl_fault=1 drops one IMR re-enable to prove the detection.
- os/ndtest.fs: generic test client over netdev for every registered device ([ND<n>:<kind>] tags): link, DHCP, ARP, ping, TCP bulk to the host peer, stats; fails on lost interrupts; route check; "[ND] ALL PASS". Idle (no FAIL) when no NIC registers.
- kernel.fs: one N2 block (ndInit (); rtlBoot (); ndTestBoot ()) before igcBoot ().
- fakenic/multi/nic2/host.sh: NIC2_FAULT=1 mode (fault fw_cfg; check expects the drop, "warn: lost interrupt", lost=1, TEST FAIL and recovered traffic).
Known (L, queued): ping RTT about 23 ms and 256 KiB TCP about 1.1 s while the ring-3 quantum delays native-proc wakes; re-measure after L's fix.
- ndKindVmNet = 4 for track H's VMM virtio-net backend: ndtest gives each vmnet link a static 10.0.(100+n).1/24 (no DHCP, no NIC tests), agreed with H.

## Claims (tests)

    harness/multi/multi.sh --mode os --machine q35 nic2
    env NIC2_FAULT=1 harness/multi/multi.sh --mode os --machine q35 nic2

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
