# Wave set I3/1216-065801-740171

- status: PENDING (queued); last wave result: DEFERRED in wave 1216-111229:stays queued for the next wave: depends on rejected LS, N2, I (unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0)
- submitted: 2026-12-16 06:58:01
- base baseline: 740866157cb59e14
- --after: I N2 LS
- files: 3 changed

## Description

I3: igc (I226) hardware offloads in the OS driver, on N2's netdev offload API (N2 set 5: ndDrvRegisterQ, ndDrvStatsX, ndCtlFeatures, ndCapRss/Tso4). Needs LS (sync must not run Wraps under schedLock) for -smp 4. REMOVES I: the old igcCaps comment line ('No TSO / VLAN offload'), now untrue. os/igc.fs:
- TSO: a context descriptor (MSS, L4LEN, MACLEN/IPLEN from the buf's +12 offsets), data descriptors with TSE and PAYLEN, cut into chunks of at most 32 KiB; a malformed TSO request is dropped with a warning.
- TX checksum offload as before; TX reclaim now goes per packet (DD on the last descriptor).
- RSS with MSI-X: 4 RX queues (Toeplitz key, 128-entry RETA, MRQC IPv4/IPv6 TCP fields, RXCSUM.PCSD), the hash delivered at +16 with ndfRxHash; 5 MSI-X vectors (4 queues + other, IVAR); 1 queue under MSI/INTx (decided before register: ndDrvRegisterQ rxQueues).
- ndCtlFeatures: RX csum/hash reporting masked as Linux does; the applied mask goes back in ndDrvStatsX (tsoSegs, rxHashed, rxCsumOk, features).
- Watchdog covers all queues; Wraps stay pure (tag only).
- fw_cfg opt/fsc/igc_selftest=1 runs, before interrupts: one 40000-byte TSO super-frame through MAC loopback, every segment checked (IP/TCP csum good, seq, length, payload, PSH last only, queue = RETA[hash]).
fakenic/multi/nic/host.sh (OS mode) turns the self-test on and requires 'selftest tso ok segs=28 bytes=40000 rxq=4' and 'msix vectors=5 rxq=4'.
Verified on shared + I + N2 set 5 (pre pure-Wrap) + the LS fix: q35/pc -smp 1 and -smp 4 ND ALL PASS, lost=0, model lint=0. Module mutables hold ints only (heap rule).
fakenic/multi/nic/os_gate.sh: when os/files.txt + kernel.fs already build igc, use the build service's EFI (B_PIN_EFI / b path efi, cached per content key) instead of a second private compile; the first selftest of this set hit the 3600 s claim timeout with that compile still waiting in the build queue.

## Claims (tests)

    bash fakenic/multi/nic/os_gate.sh
    env NIC_FAULT=1 harness/multi/multi.sh --mode os --machine q35 nic

## Selftest of this exact set

PASS 2026-12-16 06:57:07 in selftest-I3-1216-065013

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
