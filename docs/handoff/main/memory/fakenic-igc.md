---
name: fakenic I226 NIC emulator
description: fakenic/ = emulated Intel I226-V (igc) NIC model on Q's fsc-pci-model; harness + multi hook; status
type: project
---
fakenic/ (track I, 2026-12-14): F# model of Intel I226-V 8086:125C judged by Linux igc.
- Core/ (Igc.fs device, Phy.fs GPY211, Nvm.fs, PciConfig.fs, Packet.fs), Core/Tests (console exe), Native/ (NativeAOT .so, component `native:fakenic/Native`), regs/igc_regs.fs (shared with future fsc OS driver).
- harness/run_igc.sh + igc_guest.sh + igc_verdict.py + bulk_peer.py + matrix.sh; multi hook fakenic/multi/nic (slot 05.0).
- Run via `B_NATIVE=source tools/build/b run fakenic/harness/matrix.sh`. All 10 configs PASS (MSI-X/MSI/INTx, pc/q35, 2500/1000/100, 300s soak).
- Gotcha: F# sprintf/printf crashes under NativeAOT at runtime (reflection) — use $"""...""" interpolation in model code.

## OS driver (phase 2, 2026-12-14)
- os/igc.fs (driver) + os/igc_test.fs (DHCP/ARP/ping/TCP bulk client); submitted to wave as track I with claimed test fakenic/multi/nic/os_gate.sh (builds EFI with igc + `igcBoot ()` hook, multi --mode os nic q35+pc). Needs os/files.txt entries (after os/tcp.fs: fakenic/regs/igc_regs.fs os/igc.fs os/igc_test.fs) + kernel.fs hook once V's files.txt exists.
- smp1 PASS q35/pc. smp4 blocked by M's gcSafePoint-on-AP panic (repro: 2 procs yield_ 200k times, -smp 4). Wake race (ringTryWriteWake/ISR stubs force READY on running proc) -> diff sent to L; igc stub uses lock cmpxchg 3->1.
- Gotchas: `0xFFFFFFFF` sign-extends to -1 (use (1<<<32)-1); timed `sync` never times out (L fixing); PAUSE spins under icount starve the OS -> nic hook dev_os_env ICOUNT=off POST_READY_MAX=60.
- Dev scripts in scratch trackI/: build_os.sh (IGC_FILES=...), os_smp.sh (any -smp, sha check), os_run.sh (monitor RIP sampling).
