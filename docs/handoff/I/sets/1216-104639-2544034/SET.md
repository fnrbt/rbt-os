# Wave set I/1216-104639-2544034

- status: PENDING (queued); last wave result: DEFERRED in wave 1216-111229:stays queued for the next wave: depends on rejected N2 (unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0)
- submitted: 2026-12-16 10:46:39
- base baseline: 7505832afda3fa82
- --after: N2
- files: 6 changed, deleted: os/igc_test.fs

## Description

I: igc on netdev v3 (after N2 set 2), rebased on bb5b6789 (my ring-only + lost-interrupt watchdog set 1215-012122 already landed there; this diff is the netdev conversion only). REMOVES I:os/igc_test.fs (deleted + its os/files.txt line; N2's generic os/ndtest.fs is the client now) and I's old nic-hook OS check lines (rewritten for ndtest). os/igc.fs: the driver proc creates its own tx/rx/ctl/evt rings, ndDrvRegister right after the MAC read (kind igc, caps TX IP/L4 csum + RX csum, mtu 1500), ndDrvLink on link changes, ndDrvStats (incl. lost) on ndCtlStats; ctl ops Promisc (RCTL UPE/MPE), McAdd (MTA), Mtu (>1500 refused with an info line); frames are netdev bufs (ndFrame +32, 2 KiB RX buffers), RX via ndDrvDeliver; igcBoot only spawns the driver. fakenic/multi/nic/host.sh: OS check on [ND<n>:igc] + [I226] driver lines, done on '[ND] (ALL PASS|FAIL)', fw_cfg nd_port_igc, NIC_FAULT=1 self-test mode (lost=1 + TEST FAIL + ping recovered). os_gate.sh/os_soak.sh follow the ndtest output (nd_port_igc, nd_soak). Verified on shared+N2+this: q35/pc -smp 1 and -smp 4 [ND] ALL PASS lost=0; fault mode lost=1 TEST FAIL, transfer intact; 120 s pc soak with 2 flaps PASS (32 conns, lost=0); w selftest both claims PASS on the rebased overlay.
fakenic/multi/nic/os_gate.sh also: when os/files.txt + kernel.fs already build igc, use the build service's EFI (B_PIN_EFI / b path efi, cached) instead of a second private compile, which can sit in the build queue past the 3600 s claim timeout. [w: tested with since-landed dep(s) ]

## Claims (tests)

    bash fakenic/multi/nic/os_gate.sh
    env NIC_FAULT=1 harness/multi/multi.sh --mode os --machine q35 nic

## Selftest of this exact set

PASS 2026-12-16 10:46:20 in selftest-I-1216-084720 (note: tested with since-landed dep(s) )

## Latest selftest of this track (may be for an earlier version of the set)

selftest-I-1216-084600:
    08:46:05 +    5s  selftest: BUILD FAILED: (see log) -- see /home/dave/Dev/fsc/.cache/wave/waves/selftest-I-1216-084600/selftest/build.log; every claim/item that pins a failed or different build FAILS

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
