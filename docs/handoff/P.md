# Track P handoff: ACPI / AML interpreter and the ACPI power service (2026-12-16 wind-down)

## What P owns
- `os/acpi_{plat_os,obj,field,aml,res,init,dump,svc}.fs` (~5,300 lines): the AML interpreter
  (DSDT and SSDTs, namespace, full term grammar, SystemMemory/SystemIO/PCI_Config/
  EmbeddedControl regions, Field/IndexField/BankField, resource decoder, _OSI as Windows, _STA
  enumeration, _REG ordering) and the service proc `acpiMain` (acpi_svc.fs), started at boot by
  `acpiStart ()` in kernel.fs.
- `os/acpi_client.fs` is P's too, but Z asked to port it to int32 and P agreed (12-16 ~06:00).
  Keep one rule there: the EC_RW +32 value is an i64 and must not be truncated to int.
  NOT P's: os/acpi_scan.fs (T), os/ioapic.fs (I), os/ec.fs (T).
- `harness/acpi/`: difftest.sh (ACPICA acpiexec oracle vs our interpreter in fsc host mode;
  goldens in golden/, cases.txt), oracle/ (build.sh patches ACPICA), gen.py, plat_host.fs,
  corpus/, os_test.sh (EFI with the service + harness/multi with Linux as referee),
  poweroff_hook.fs.
- `harness/multi/devices/acpi/` (multi hook): Linux lists /sys/bus/acpi, GPEs, thermal zones and
  power supplies; QMP power-button injection (inject.py); thermal SSDT tz.asl/tz.aml. The OS side
  is compared on path/_HID/_STA, enabled GPEs, @TZ, @AC/@BAT and the power-button event.

### Service request kinds (msg payload: +0 kind, +4 status, +8 reply ring, +16.. args)
1 FIND, 2 EVAL, 3 RES, 4 PRT, 5 SUBSCRIBE, 6 NOTIFY, 7 EC_QUERY, 8 EC_UP -> 9 REG_DONE,
10 ROUTE (PCI INTx via _PRT and link devices, Linux penalty rules), 11 POWEROFF, 12 REBOOT
(both quiesce first, then _TTS/_PTS/_SST and PM1 / reset; reply only on failure),
13 GPE_REGISTER (+16 gpe, +24 ring; driver gets gpe+1 ints), 14 QUIESCE_REGISTER (+16 ring,
+24 timeout ms, +28 order 10 display/20 net/30 USB/40 storage, 0=50, +32 name),
15 QUIESCE (to the driver: +8 ack ring, +16 target 5=S5 6=reboot 3=S3, +20 slot), 16 QUIESCED,
20 EC_RW (served by T's ecProc: +16 addr, +20 bits, +24 write, +32 value i64).

## Landed (all time)
- P/1214-215428-2650712: interpreter, harness, oracle.
- P/1214-233119-3950171: SCI/GPE, quiesce, thermal/AC/battery, EC via messages, GC tripwire, hook.
- P/1216-025317-3345016 (wave 1216-103245, today): the list set. Service files in os/files.txt
  after acpi_client.fs, acpiStart () in kernel.fs, xhci console reboot/poweroff through the
  service, 120 s power-button wait, unanchored hook matches, last-line-per-key @GPE/@AC/@BAT,
  @AC/@BAT re-listed after EC_UP, S70 skip with T's ec hook.

## Pending sets
None in the queue.

## Unsubmitted work: scratchpad/handoff/P/ (details in overlay/NOTES.txt)
1. p2-fix-only/ = set P.2, URGENT. L's LU (USB input, -smp 1) is waiting on it. Contents:
   - the ACPI proc yields every main-loop round, between bring-up phases and per device;
   - aSleep yields;
   - the SCI ISR saves and restores IOREGSEL.
   Not VM-tested: three selftests died on infra (VM queue timeout, then the qmp.sock path length
   that R5 fixed).
2. overlay/ = P.2 + P.3 (processor objects: @CST with Linux acpi_idle rules, @PSS/_PPC; cpu.asl
   SSDT; hook compares @CST with Linux cpuidle). The difftest cpu case is SAME vs ACPICA;
   OS-vs-Linux was never run. host.sh is 3-way merged with R5's change.
3. int32-draft/: the first int32 port of acpi_plat_os.fs and acpi_svc.fs. Reference only. It
   breaks the layer rule (it adds local helpers), so redo it against RC's v1 layer.

## Open bugs / evidence
- LU (L's USB-input test) on -smp 1: the console answers "help", then no kbd/mouse events.
  - Suspect: proc.fs `sync` returns without yielding when an event is already ready, so the
    ACPI loop could spin. P.2 adds a yield per round.
  - L's LY (sync yields after 64 immediate returns) did NOT fix LU, so the cause may be
    elsewhere, e.g. T's btnStart or a long bring-up.
  - Ruled out: IOREGSEL clobber, since USB uses MSI-X (L).
  - Not measured: how long acpiMain's bring-up runs without yielding on TCG. My estimate is
    seconds. L reran with a 400 s timeout; ask L for the serial log
    (scratchpad/trackL/exp/usbin-2685066/fsc-fakegpu-vfio-qemu.log): check when
    '[acpi] service ready' appears, and whether 'isr=N' climbs.
- GC safety: interpreter state is in module globals, which are not GC roots. Mitigation: a 32 MB
  heap, idle GC off, and a tripwire that withdraws the service. Proper fix: K's rooted per-proc
  globals; then make acpiReplyRings per-proc.

## Next steps, in order
1. Selftest and submit p2-fix-only as P (claims in overlay/NOTES.txt); give L the id.
2. Selftest and submit P.3 (overlay/ minus the fix) --next, with claims difftest.sh + the three
   os_test claims. If @CST differs from Linux's ACST lines, compare the acpi_idle rules first:
   C2 latency <= 100, C3 <= 1000 plus bus-master, FFH = MWAIT only if CPUID.1:ECX[3].
3. int32 / rbt port on RC's v1 layer (units.fs, raw.fs, addr.fs, hw.fs, dma.fs, time.fs, rt.fs,
   stubs.fs) once it lands:
   - acpi_plat_os.fs: port I/O, PCI config and table/SystemMemory access through hw.fs/addr.fs.
   - acpi_svc.fs: FADT register block via hw.fs; TSC/timeouts via time.fs (syncUs, Deadline);
     ctx/heap stats via rt.fs; i64 payload fields typed.
   - The interpreter files (obj/aml/field/res/init/dump) are already int64 for every AML value;
     intcat finds only false positives there. RB6: acpi_obj.fs passes rbt's front end and
     lowering; codegen waits on RB5's array alloc. No rbt rewrite needed.
   Small sets, ask RC (a03f98aecb829e11b) about anything missing; no local helpers.
4. Lid and thermal Notify end to end via EC _Qxx; Phase-2 leftovers: slack implicit return,
   nsrepair, Load/LoadTable/Unload, mutex sync levels on SMP, GenericSerialBus.
5. After K's rooted globals land: drop the no-GC mitigation; OS-side FSC_GC_TORTURE run.

## Rulings to keep
- Processes interact ONLY by ring messages (+ refcounted buf handles); no cross-proc closures; ISRs
  only set a WaitFlag / wake a waiter.
- No proc-heap pointers in module mutables.
- Port: abstract HW (hw.fs), no compiler/runtime knowledge outside rt.fs/stubs.fs, F# units on every
  dimensioned number, no local helpers; an int->int64 widening alone is rejected. Rings/msgs stay
  until M6 (RingH/MsgH).
- OS compiles: `b slot --pe --` (or --remote-ok). One pending set per track; --next for follow-ups;
  w selftest before submit. Don't edit docs/handoff/ in the repo.

## External inputs
- ACPICA source for the oracle: harness/acpi/oracle/build.sh ACPICA_SRC OUT (any recent
  acpica-unix release; the local copy was acpica-master in scratch dl/, not kept).
- The real-laptop DSDT/SSDT corpus (7/7 laptop diffs SAME) is local scratch only, not in the repo
  and not copied (machine-identifying).
- No firmware blobs, no mdai.
