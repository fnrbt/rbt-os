# Wave set Z.4/1216-062127-3445500

- status: PENDING (queued); never gated
- submitted: 2026-12-16 06:21:27
- base baseline: 582ef65193a00086
- --after: RC.4 Z.3
- files: 1 changed

## Description

Z.5 (after Z.3/Z.4, RC.4): int32 port of os/ioapic.fs. The IOAPIC window is a MmioBase (ioapicMmio, ioapicBaseM ()), registers via mmioRd32/mmioWr32; the MADT address is zero-extended into int64; the all-ones absent check is bit tests. ioapicBase stays as the raw int mirror for acpi_svc/ec/i2c_hid/xhci, marked '// int32-port: retype when users move (ioapicBase)'. Behaviour-neutral under fsc. REMOVES I: ioapicWrite's raw ptrWrite32 IOWIN line (same write, now mmioWr32).

## Claims (tests)

    tools/build/b path efi

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

selftest-Z.4-1216-060238:
    06:40:20 + 2262s  selftest: BUILD FAILED: efi (22f1e472d8a62eb21294) -- see /home/dave/Dev/fsc/.cache/wave/waves/selftest-Z.4-1216-060238/selftest/build.log; every claim/item that pins a failed or different build FAILS
    06:40:22 + 2264s  claim:Z.4:0: FAIL (build failed: efi)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
