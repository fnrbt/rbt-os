# Wave set B6/1216-043248-439879

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:32:48
- base baseline: ad9f53c5ce699508
- --after: B5 G6
- files: 4 changed

## Description

B6 (after B5; coordinator request): Raptor Lake as data only, i.e. two descriptors and no model code. rpl-s (8086:A780) = ADL-S display/GT with rev 0x04 (GT D0, display D0: adls_rpls_revids / adl_s_rpl_s_steppings) and DDR5 x2 with 3 QGV points; i915 enables GuC submission there by default. rpl-p (8086:A7A0) = ADL-P with rev 0x04 (GT C0, display E0: adlp_rplp_revids / adl_p_rpl_pu_steppings) and the RPL-P OpRegion BIOS string. Options --platform is now data-driven: any Platform.all name, with or without the dash; the error lists the names. Probe script: rpl-p also forces --stolen-mb 128 (laptop). Core 797/0 (new testRpl: ids, revision, display family, stolen default, pcode mem info, unknown platform rejected). Linux strict PASS, HWLINT 0, on bb5b678+B4+B5+this. rpl-s probe: 'alderlake_s/raptorlake_s (device ID a780) display 12.00 stepping D0', GuC submission enabled. rpl-p probe: 'alderlake_p/raptorlake_p (a7a0) display 13.00 stepping E0'. rpl-s DP 2560x1440. rpl-p DP-alt TC1 2560x1440 (tc1 phy ownership=display). Resubmitted with B5: Tests.fs keeps the shared tree's repo-relative GOP seed path. Rebased onto G6 (Options.fs keeps G6's --lmem-gb/--rebar/--dg2-sku next to the data-driven --platform match; Platform.fs/Tests.fs on G6's versions). Composed check: wave candidate + B5 + B6 + B7 core 894/0. Resubmitted on B5/1216-042802 (G6/1216-042620).

## Claims (tests)

    P=$(tools/build/b path coretests | tail -1); dotnet "$P" 2>&1 | tail -3 | tee /dev/stderr | grep -q " 0 failed"
    WORKDIR=$PWD/fakegpu/runs/wave-B6-rplp-dpalt-$$ BACKEND_MODE=inqemu HW_LINT=1 EXTRA_MODEL_ARGS="--platform rpl-p --ext-sink dp:2560x1440 --ext-port tc1" bash fakegpu/harness/accept_linux.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
