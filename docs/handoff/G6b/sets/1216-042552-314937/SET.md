# Wave set G6b/1216-042552-314937

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:25:52
- base baseline: afd6c2c29f4474d5
- --after: G6
- files: 2 changed

## Description

G6b (after G6): DG2 seed fix found by J2. DeviceState.apply rewrote GGTT PTEs from g.Ggtt's resolved addresses, so an LMEM page (Mem.LocalTag | off) came back as LocalTag|off|valid: LM bit 1 clear and bit 63 set. i915 then rejected the inherited fb ('Initial plane FB PTE unsuitable', initial_plane_phys is_local mismatch) on every OS-then-Linux DG2 run. Now the restored PTE is what the driver wrote (off | GEN12_GGTT_PTE_LM | valid), and the stolen-rebase branch leaves LMEM addresses alone. iGPU unchanged (g.Ggtt is never tagged there). Core test: LMEM GGTT PTE 0x810003 round-trips dump -> seed. Core tests 776/0.

## Claims (tests)

    env PLATFORM=dg2 BACKEND_MODE=inqemu EXTRA_MODEL_ARGS="--dg2-sku g12 --ext-sink hdmi:1920x1080" fakegpu/harness/accept_linux.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
