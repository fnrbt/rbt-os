# Wave set RB7.3/1216-062142-3453454

- status: PENDING (queued); never gated
- submitted: 2026-12-16 06:21:42
- base baseline: 582ef65193a00086
- --after: RB7.2
- files: 3 changed

## Description

RB7.3 (GPU register overlays for rbt): [<Struct>] -> [<Struct; RawOverlay>] on the 37 register structs of fakegpu/regs/intel_regs.fs (in os/files.txt; also compiled by .NET in fakegpu/regs/RegsCheck), and fakegpu/regs/HostPrelude.fs declares RawOverlayAttribute for the .NET side (fsc gets it from os/addr.fs, RC.4). Attribute lines only; RegsCheck builds and runs with it (checked locally). Claim scripts/test_raw_overlay_regs.sh: no bare [<Struct>] left in intel_regs.fs, >= 37 overlays, HostPrelude declares the attribute.

## Claims (tests)

    bash scripts/test_raw_overlay_regs.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
