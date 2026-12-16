# Track T handoff (fakehid: touchpads, EC, OS input; laptop devices) — 2026-12-16 wind-down

## Owns
- fakehid/ (Native EC bits shared with P): Core (Bus, I2cHid, Gesture, Ptp, ElanI2c, Gpio, DwI2c, Lpss, Model, Ec),
  harness (gen_ssdt.py, gen_ssdt_ec, verdict.py, elan_verdict.py, os_verdict.py, ec_os_verdict.py, evcap.c, gestures/),
  multi hooks fakehid/multi/{touchpad,elan,ec}, fakehid/osdev/{build_efi.sh,wave_test.sh}.
- OS: os/input.fs (input event rings API, agreed with L), os/acpi_scan.fs, os/lpss_i2c.fs, os/pch_gpio.fs,
  os/i2c_hid.fs (I2C-HID PTP driver + touchpad/EC IRQ stub tpdBuildIsr), os/elan_i2c.fs, os/touchpad.fs,
  os/ec.fs (ACPI EC driver proc, ring-only to P's ACPI service), os/acpi_buttons.fs, os/amd_fch.fs (pending, T.2).
- OS side of AP's fakefch (AMD FCH) touchpad: fakefch/harness/test_fch_os.sh, OS mode of fakefch/multi/amdfch/host.sh.

## Landed today
- T/1216-033011-3738832 (wave 1216-103245): ELAN second touchpad (Core/ElanI2c.fs, --pad elan, gen_ssdt --pad elan,
  multi/elan + elan_verdict.py, os/elan_i2c.fs + os/touchpad.fs), lid/hotkeys pieces.
- Tb/1216-085419-3966755 (wave 1216-103245): input.fs inputTight/inputBackoff (bounded producer yield while a SYN
  subscriber ring has < min(128, cap/2) words free; used by tpdDrain and elanDrain) -> fixes OS-side input ring drops
  (dropped=69..380 in touchpad claims, wrongly blamed on K's KM earlier); tpdBuildIsr saves/restores IOAPIC IOREGSEL.
- Earlier: T/1214-215348, T/1214-235015-4149470 (touchpad OS driver, EC, input.fs).

## Pending sets
- T.2/1216-070331-1081387 (after T, AP2, RC): AMD FCH touchpad (os/amd_fch.fs AMDI0010 I2C + AMDI0030 GPIO, i2c_hid AMD
  path, os_verdict/fch claim). Claims: test_fch_os.sh, fakehid/osdev/wave_test.sh, fakehid/multi/ec/wave_test.sh.
  STALE: blocked (AP2's chain pulls in held Q3) and pre-RC.22 offsets. Should be replaced by overlay T.2d (below).

## Unsubmitted work (scratchpad/handoff/T/overlay/, see overlay/NOTES.txt for per-set state)
- T.2d: T.2 rebased on RC.22 int<bytes> offsets. Builds; touchpad+EC claims PASS, fch picasso/q35 PASS, fch cezanne/pc
  never ran (killed in VM queue at wind-down). Submit as `w selftest/submit T.2 <ovl> --replace --after AP2,RC.22`
  (T, Tb now landed) with desc descs/T2ddesc.txt and the 3 tests above.
- T.3..T.6: int32/rbt port of T's OS files (raw-page tables, KPtr/MmioBase, [<PerProc>]/[<Immutable>], int64 TSC,
  ec/acpi_buttons port, input.fs table on a raw page). Pre-RC.22 offsets; T.3 partly selftested, T.4-T.6 compile-only.
- Tdbg: debug overlay (dbgProc state dump) used for L's HID stall; not for submission.
- scripts/: mktree.py (materialize overlay as symlink tree), i32rep.sh (int32 report runner: args tree, report, efi;
  uses K's fsc.dll --int32-report), retype_offsets.py (RC's RC.22 migration copy), acbat.sh/svc_test.sh/t2_test.sh (older).
- irqwait.fs.held: optional held irqwait refactor.

## Findings: L's HID stall (LU, USB keyboard input to console) — Tdbg
- Tdbg run (selftest-Tdbg-1216-100756, dbgProc dumping console/input state every 15 s) showed: console proc SLEEPING
  with its waiter registered on its input ring, ring fully consumed (head=tail=84); btnMon saw only 17 KEY events where
  the script typed 20: 3 key events (Enter among them) never reached input.fs at all.
- Cause (confirmed by L): xhci kept only 1 interrupt-IN transfer in flight per endpoint, so HID reports arriving
  back-to-back were merged/lost before inputPost. L's fix keeps 4 transfers in flight per endpoint (L's set, selftest
  was running). Nothing for T.
- Ruled out: console stack overflow (fsc eliminates those tail calls); console dropping keys from its ring (ring drained,
  drops 0); lost wake in input.fs (inputWake runs outside inputEvLock and syncBlock double-checks under schedLock).

## Open bugs / notes
- IOAPIC IOREGSEL race: Tb fixed T's ISR stub; P fixes the SCI ISR; I (ioapic.fs owner) adds a lock + IF-save once
  rbt has cpu_read_flags.
- w's files.txt "adjacent fallback" merge: checked for T.2d's chain (selftest-T.2-1216-085955 tree) — order correct.
  Re-check after any rebase (E's selftest got a wrong order from this path).
- fsc codegen fragility: keep ec.fs/i2c_hid.fs functions small.
- Not started: Linux "Lid Switch"/"Video Bus" evdev checks in the EC verdict.

## Next steps, in order
1. Rebuild T.2d's selftest: --replace --after AP2,RC.22 (drop landed T/Tb), check composed os/files.txt order, run the
   3 claims, submit, tell main + RC.
2. Port T.3..T.6 onto RC's HW/runtime layer v1 (units/raw/hw/dma/time/rt): run retype_offsets.py, fix REVIEW lines,
   replace local helpers (inputTabInit/tpdTabInit, ecNow/ecTscMs, btnPayK, tpdPtr32) with layer equivalents; chain
   T.3 --after T.2,V6,RC.5,RC.8,RC.22 (whatever is still pending); selftest (fch OS, osdev, ec, elan) and submit in order.
3. Coordinate with M: after M7a (ring handles) use ringCapacity/ringUsed in inputTight (M said it will convert it).
4. Lid/Video Bus evdev checks in the EC verdict (task c).

## Rulings to keep
- Processes interact only via rings/messages; ISRs only set a WaitFlag/wake a waiter; no proc-heap pointers in module
  mutables. Freezes: no new fsc intrinsics; no proc/GC/context-model or boot-handoff changes; no new fake-closure stub
  calls or ISR stubs calling F# closures.
- int32/rbt: addresses KPtr/PAddr/MmioBase (addr.fs); offsets int<bytes> since RC.22 (kAddL int64<bytes>, kDiff
  int64<bytes> compared with 0L<bytes>, negative literals parenthesised); shared module tables -> raw pages
  (pageAllocK, KPtr in a scalar global); per-proc arrays [<PerProc>], constant tables [<Immutable>] (os/rc_attrs.fs);
  per-driver state in a small record in the driver proc's own heap (main's ruling via I/RB6); use RC's layer, don't
  invent new helpers. GC heaps for data structures only; bulk data in out-of-heap ref-counted buffers.
- Wave: overlays + w selftest/submit only; desc must say "REMOVES <track>:<what>" when deleting landed lines;
  VM cap 3/track; no mdai; never /tmp; headless only (never DISPLAY=:1).

## External inputs
- Linux guest kernel 7.0.0-48-generic host modules (elan_i2c=m, i2c_hid_acpi, pinctrl-tigerlake/amd, i2c-designware,
  PM_DEBUG=y); iasl. No firmware needed. QEMU from tools/build/b.
- Reference sources (downloaded data, not committed): mainline Linux drivers/input/mouse/elan_i2c_*, drivers/hid/i2c-hid,
  drivers/platform/x86/intel/{hid,vbtn}.c, drivers/pinctrl/pinctrl-amd.c, drivers/i2c/busses/i2c-designware-*.

## CORRECTION (main, wind-down): the L HID stall is NOT solved
The "one transfer in flight" explanation above is WRONG. L's 4-in-flight fix FAILED its selftest
(selftest-LU-1216-103401): that time the mouse stopped and the keyboard kept working. One HID endpoint
stops for good while the other keeps working. QEMU usb-kbd queues 16 keys, so slow re-arm doesn't lose keys.
The root cause is still open; L.md has the current evidence and the debug/A-B plan.
