# Wave set G3e/1216-051835-1072451

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:18:35
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 1 changed

## Description

G3e (CmdTable): regenerated the cmd3d rows. The generator matched the opcode field by exact name, so 7 media/VDEnc rows took a wrong opcode. Corrected: MFX_VP8_PIC_STATE (mask 0xffff0000, value 0x74000000), MFD_VP8_BSD_OBJECT 0x74280000, VDENC_WEIGHTSOFFSETS_STATE / CMD2 / CMD1 / CONTROL_STATE 0x70880000..0x708b0000, VD_CONTROL_STATE 0x738a0000. Before, 0x7000/0x7100 were misnamed MFX_VP8_PIC_STATE (G7 hit this; G7 decodes by opcode, so no ordering is needed). 3DSTATE_DEPTH_BOUNDS keeps length mask 0xff. Also fixed the file's leading newline. No other rows changed.

## Claims (tests)

    tools/build/dn run -c Release --project fakegpu/Core/Tests/FakeGpu.Core.Tests.fsproj > "$TMPDIR/ct.out" 2>&1; rc=$?; tail -3 "$TMPDIR/ct.out"; [ $rc = 0 ] && tail -3 "$TMPDIR/ct.out" | grep -q " 0 failed"

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
