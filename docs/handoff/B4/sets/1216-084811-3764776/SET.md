# Wave set B4/1216-084811-3764776

- status: PENDING (queued); never gated
- submitted: 2026-12-16 08:48:11
- base baseline: c8747ce786037d98
- --after: (none)
- files: 1 changed

## Description

B4 (coordinator request): remove the dead pcode branch in Display.fs. PowerMgmt.write runs before Display.write and answers every READY memory/SAGV command (0x0D/0x0E/0x23), so Display.pcuDispatch 0x0D/0x0E cases were unreachable; Display.pcu now just completes any other READY command. No behaviour change: Core 733/0. (Resubmitted fresh, same Display.fs edit. The claim is now the coretests BUILD only: on today's baseline the suite aborts in testStolenSeed (seed_gop_1024x768.json is not staged), which B4.2, chained after this set, fixes. B4.2 and B5..B7.3 run the full suite.)

## Claims (tests)

    tools/build/b path coretests | grep -q "\.dll$"

## Selftest of this exact set

PASS 2026-12-16 08:48:10 in selftest-B4-1216-084802

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
