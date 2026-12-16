# Wave set N2.2/1216-053208-1671595

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:32:08
- base baseline: f4218739c7ed43f6
- --after: N2
- files: 6 changed

## Description

N2 set 6 (after N2 set 5): stack/driver offloads end to end on the RTL8125 (agreed with I, who owns the igc side).
- os/rtl8125.fs: caps TxIp|TxL4|Tso4|RxCsum|VlanTx|VlanRx. TSO uses the r8169 v2 descriptors: opts1 GTSENV4 | l4off<<18, opts2 mss<<18, and the L4 field holds the pseudo-header sum without the length. Counts TSO segments and RX checksum-OK. Handles ndCtlFeatures (feature toggles; RX checksum flags are masked when the feature is off; a TSO buf is dropped if TSO is off). Stats go through ndDrvStatsX.
- os/net.fs, tcp.fs, netsvc.fs: the TCP sender batches app sends (tcDirty/tcFlush after each drain) and, when netTsoOk (Tso4, TxIp and TxL4 in both features and caps), builds TSO super-frames of up to 43 x MSS. The stack checks the RX checksum in software only when the NIC gives no verdict. New app op nmFeatures (15).
- os/ndtest.fs: perf test (fw_cfg nd_perf_kb), offload off then on, for each device: "[ND<n>:k] perf offload=off|on features= tx_mbps= rx_mbps= ok=" plus an "offload stats" line.
- fakenic/multi/nic2/host.sh: passes nd_perf_kb (NIC2_PERF_KB, default 1024) when not in fault mode, and requires both perf lines ok=1, tso_segs>0 and rx_csum_ok>0.
Verified (q35, -smp 1): nic2+vnet PASS. rtl8125: tso_segs=828, rx_csum_ok=1822, stack_tso_frames=29. Throughput is still bounded by wake-to-run latency (L's scheduler work), not by the stack.
- ndtest: the unregister test's dummy driver waits up to 60 s (was 5 s) for the client's go-ahead (REMOVES N2: its own 5 s wait), so slow -smp 4 runs cannot race.

## Claims (tests)

    harness/multi/multi.sh --mode os --machine q35 nic2 vnet
    env NIC2_FAULT=1 harness/multi/multi.sh --mode os --machine q35 nic2

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
