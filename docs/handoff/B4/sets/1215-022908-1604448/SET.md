# Wave set B4/1215-022908-1604448

- status: PENDING (queued); never gated
- submitted: 2026-12-15 02:29:08
- base baseline: c8747ce786037d98
- --after: (none)
- files: 1 changed

## Description

B4 (coordinator request): remove the dead pcode branch in Display.fs. PowerMgmt.write runs before Display.write and answers every READY memory/SAGV command (0x0D/0x0E/0x23), so Display.pcuDispatch 0x0D/0x0E cases were unreachable; Display.pcu now just completes any other READY command. No behaviour change: Core 733/0.

## Claims (tests)

    P=$(tools/build/b path coretests | tail -1); dotnet "$P" 2>&1 | tail -3 | tee /dev/stderr | grep -q " 0 failed"

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
