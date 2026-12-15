# Track P handoff: ACPI / AML interpreter and the ACPI power service

## What P owns
- `os/acpi_client.fs` (after os/proc.fs; already in os/files.txt): the client API. Request ring
  `acpiReqRing`, `acpiSvcUp`, `acpiCall`, `pciIrqRoute`, `acpiSvcPoweroff/Reboot` (fall back to
  the direct pci.fs path), the driver side of quiesce (`acpiQuiesceRegister ring tmoMs order name`,
  `acpiQuiesceAck`), and the EC message path (`acpiEcRing`, `acpiEcRw` = kind 20 EC_RW to T's
  ecProc).
- `os/acpi_{plat_os,obj,field,aml,res,init,dump,svc}.fs` (~5,300 lines with acpi_client): the
  AML interpreter (DSDT and SSDTs, namespace, full term grammar, SystemMemory/SystemIO/PCI_Config/
  EmbeddedControl regions, Field/IndexField/BankField, resource decoder, _OSI as Windows, _STA
  enumeration, _REG ordering) and the service proc `acpiMain` (acpi_svc.fs).
  **NOT yet in os/files.txt and not started at boot: that is the unlanded "list set" below.**
- `harness/acpi/`: `difftest.sh` (ACPICA acpiexec oracle vs our interpreter in host mode,
  8 cases, goldens in golden/), `oracle/` (build.sh patches ACPICA aemain.c), `gen.py`,
  `plat_host.fs`, `corpus/`, `os_test.sh` (builds an EFI with the service and runs
  harness/multi with Linux as the referee), `poweroff_hook.fs`.
- `harness/multi/devices/acpi/` (multi hook): Linux lists /sys/bus/acpi, GPEs, thermal zones and
  power supplies; QMP power-button injection (inject.py); thermal SSDT tz.asl/tz.aml. The OS
  side is compared on path/_HID/_STA, enabled GPEs, @TZ and @AC/@BAT, and the power-button event.

### Service request kinds (msg payload: +0 kind, +4 status, +8 reply ring, +16.. args)
1 FIND, 2 EVAL, 3 RES, 4 PRT, 5 SUBSCRIBE, 6 NOTIFY, 7 EC_QUERY (fire-and-forget), 8 EC_UP ->
9 REG_DONE, 10 ROUTE (PCI INTx via _PRT and link devices, Linux penalty rules), 11 POWEROFF,
12 REBOOT, 13 GPE_REGISTER (+16 gpe, +24 the driver's ring; it gets gpe+1 ints), 14
QUIESCE_REGISTER (+16 ring, +24 timeout ms, +28 order, +32 name), 15 QUIESCE (to the driver:
+16 target 5=S5 6=reboot 3=S3, +20 slot), 16 QUIESCED (ack), 20 EC_RW (served by T's ecProc:
+16 addr, +20 bits, +24 write, +32 value).
Events: SCI through the MADT ISO and IOAPIC; the ISR only bumps a counter and wakes the service
(WaitFlag). Fixed power/sleep buttons; _Lxx/_Exx; runtime GPEs = methods minus _PRW wake GPEs
(the ACPICA rule); Notify to subscribers. Thermal and battery values are logged in Linux units.

## Landed
- P/1214-215428-2650712: the interpreter, harness and oracle (inert files).
- P/1214-233119-3950171: SCI/GPE/events, quiesce protocol, thermal/battery/AC logging, EC via
  messages, the GC tripwire, and the acpi multi hook.

## Pending sets
None. P/1215-010625-745891 (the list set) was REJECTED in wave 1215-014613, claim:P:1. Cause: a
hook bug, not the OS. The OS did log the power-button event, but another proc printed "."
without a newline, so the line became ".[acpi] event: fixed power button" and my check was
anchored with ^. Fixed in the overlay.

## Unsubmitted work: handoff/P/overlay/ (see overlay/NOTES.txt) and handoff/P/list-set.patch
Base bb5b678924e39d87. It compiles, but the claims were NOT re-run (killed at wind-down).
1. The list set (patch): service files after os/acpi_client.fs in os/files.txt; `acpiStart ()`
   before the PS/2 section of kernel.fs (L approved); xhci.fs console reboot/poweroff through the
   service (L asked for this); guest.sh power-button wait 20 s -> 120 s.
2. Hook fixes: unanchored OS markers; last @GPE/@AC/@BAT line per key wins (host.sh); os_test.sh
   ACPI_DEVS knob and unanchored S5/PWR matches.
3. acpi_svc.fs: re-print @AC/@BAT after EC_UP (T found BAT0 present=0 vs Linux 1, because the
   lines were printed before the EC was bound); GPE_REGISTER logs its @GPE line (Linux lists
   GPE 16 enabled with the EC).

## Open issues
- GC safety (M's audit): the interpreter state lives in module globals, which are not GC roots
  for the service proc. Mitigation in place: a 32 MB heap (391 KB used after init), idle
  collection off, and a tripwire that withdraws the service (acpiReqRing <- 0; clients fall back)
  if a collection happens anyway. Proper fix: rooted per-proc globals (K); then
  `acpiReplyRings` (a boot-heap array indexed by pid) becomes a per-proc mutable. Host-mode
  difftest passes under FSC_GC_TORTURE=1, where globals are reachable.
- Battery/AC vs Linux with T's EC: not yet passing in a run; fix 3 above is the expected cure.
  Linux reference: BAT0 present=1 status=Charging energy_full_design=52000000 energy_full=49400000
  energy_now=39520000 power_now=24000000 voltage_now=11880000 voltage_min_design=11400000
  capacity=80; ADP1 online=1. T's logs are under fakehid/runs/acbat-1944231/ (scratch);
  repro: scratchpad/trackT/acbat.sh.
- fsc workarounds still in the code: putS of an if-expression string literal (use helpers /
  `pick`); no while loop inside an if branch (helpers); short helper names collided (rd ->
  resD).

## Next steps, in order
1. Rebase the overlay onto the current baseline (merge the os/files.txt line with any newer
   files.txt edits), then `w selftest P <overlay> --patch list-set.patch` with the 4 claims in
   overlay/NOTES.txt. Submit.
2. Tell T (EC, ec.fs) and J2 (display quiesce client, registers "DISP" order 10 300 ms) the set
   id; NIC and storage drivers should register for quiesce too (order 20/40).
3. Processor objects (_PSS/_CST/_PPC) as service queries; compare with Linux's
   /sys/devices/system/cpu/cpufreq where QEMU exposes it.
4. Lid and thermal Notify 0x80 end to end via EC _Qxx (T's EC model), and an OS power-status
   service fed from @AC/@BAT.
5. Phase-2 leftovers: slack-mode implicit return, nsrepair, dynamic Load/LoadTable/Unload, mutex
   sync levels on SMP, GenericSerialBus.
6. Once K's rooted globals land: drop the no-GC mitigation and add an OS-side FSC_GC_TORTURE
   run of the service.

## External inputs
- ACPICA source for the oracle: harness/acpi/oracle/build.sh ACPICA_SRC OUT (any recent
  acpica-unix release; verified: the rebuilt oracle output matches golden/q35.txt).
- Real laptop DSDT/SSDT sets used for the 7/7 laptop diff are NOT in the repo (local scratch
  only). The repo corpus is the QEMU tables, touchpad SSDTs, opcode tests and the EC case.
- No mdai usage; no firmware blobs.
