# Wave set P/1215-010625-745891

- status: NOT QUEUED; last wave result: REJECTED in wave 1215-014613:culprit: its own claimed test(s) fail: claim:P:1
- submitted: 2026-12-15 01:06:25
- base baseline: 12f430a06aa7a02e
- --after: (none)
- files: 4 changed

## Description

P list set: turn on the ACPI service. os/files.txt: os/acpi_{plat_os,obj,field,aml,res,init,dump,svc}.fs right after os/acpi_client.fs (natural order; K round 6 makes duplicate value names distinct; no type-name clashes). kernel.fs: acpiStart () before the PS/2 keyboard section (L approved). xhci.fs conExec: reboot/poweroff go through the service (acpiSvcReboot/acpiSvcPoweroff: quiesce registered drivers, _TTS/_PTS/_S5, then the pci.fs PM1 write/reset; direct fallback if the service is gone; L asked for this). harness/multi/devices/acpi/guest.sh: Linux waits up to 120 s for the injected power-button press (20 s missed it on a loaded host). Selftest on f1eceae3: difftest 8/8, OS vs Linux q35+pc PASS, quiesce+poweroff q35+pc PASS.

## Claims (tests)

    harness/acpi/difftest.sh
    harness/acpi/os_test.sh q35 pc
    ACPI_POWEROFF_TEST=1 harness/acpi/os_test.sh q35 pc

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
