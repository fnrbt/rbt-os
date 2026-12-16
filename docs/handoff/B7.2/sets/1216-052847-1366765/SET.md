# Wave set B7.2/1216-052847-1366765

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:28:47
- base baseline: aa21b6991aac4726
- --after: B7
- files: 5 changed

## Description

B7.2 (after B7; MTL stage 1, step 1): GMD_ID registers and MTL forcewake domains. Linux strict on --platform mtl (i915.disable_display=1) failed with a WARN at uncore_forcewake_init, 'Missing case (media.ip.ver == 0)', then -ENODEV: graphics 12.70+ learns its IP versions from GMD_ID, and the model had none. (1) Platform.fs: new descriptor field GmdIds (offset, value) plus Platform.gmdId arch rel step. mtl: GMD_ID_GRAPHICS 0xD8C = 12.70 B0, GMD_ID_MEDIA 0x380D8C = 13.00 C0, GMD_ID_DISPLAY 0x510A0 = 14.00 C0. These are production steppings, past the A0..B0/C0 workaround windows in intel_gt_mcr/intel_rc6/i915_perf. Empty on every older platform. IntelModel puts them in BAR0 at reset. (2) Regs.fs I915_FORCEWAKE_REQ_ACK_MTL, the intel_uncore.c fw domains for 12.70+: primary GT GT->FORCEWAKE_ACK_GT_MTL 0xDFC and RENDER; media GT (GSI 0x380000) GT, VDBOX0, VDBOX2, VEBOX0, GSC (0xA618->0xDF8). Display.forcewake uses the platform's table; the gen12 table is unchanged for ADL/TGL/RPL/DG2. Rc6 exit latency still applies only to the gen12 registers. Core 901/0 on chain + this (new checks in testMtlDesc: GMD values, GT and media acks, release). The Linux probe is still red at the next MTL block (BAR2 stolen window); this set does not claim it.

## Claims (tests)

    P=$(tools/build/b path coretests | tail -1); dotnet "$P" 2>&1 | tail -3 | tee /dev/stderr | grep -q " 0 failed"

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
