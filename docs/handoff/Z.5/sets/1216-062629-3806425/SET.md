# Wave set Z.5/1216-062629-3806425

- status: PENDING (queued); never gated; HELD in the merge queue: R 12-16 08:5x: FLAGDAY held until resubmitted --after RC.22 (coordinator); auto-released then
- submitted: 2026-12-16 06:26:29
- base baseline: 9308f3936e5d0a52
- --after: P RC.3 Z.4
- files: 1 changed

## Description

Z.5 (after Z.4, P, RC.3): int32 port of os/acpi_client.fs (P handed it over). Msg payloads are KPtr via acpiPayloadK (kRd/kWr); ring and msg handles stay ints until M6; the EC value at +32 is an int64 through kWr64/kRd64 (P's fix, no truncation); acpiCallTmo takes microseconds (syncUs) and acpiSvcPower passes 30 s as 30000000 us (the old 30000000*tscPerUs overflows int32). Exported signatures unchanged.

## Claims (tests)

    tools/build/b path efi

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
