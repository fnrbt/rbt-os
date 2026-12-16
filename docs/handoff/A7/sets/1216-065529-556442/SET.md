# Wave set A7/1216-065529-556442

- status: PENDING (queued); never gated
- submitted: 2026-12-16 06:55:29
- base baseline: b52dcfe7860d033d
- --after: A6 RC.5
- files: 2 changed

## Description

A7 (track A, after A6, RC.5): last step of the HDA int32 port, using RC.3 and RC.5. Behaviour-neutral under fsc.
- os/hda.fs: the driver proc's 5 ms tick is syncUs evt 5000 (was sync with 5000*tscPerUs TSC ticks). The BAR is mapped with mmioMapRange hdaBar 8192. Before, it was pageMapIdentity4k (int hdaBar) twice, and the BAR is above 4 GiB (0xc0_0010_0000), so that cast truncates under int32.
- os/hda_test.fs: every timed wait goes through syncUs (atWait evt ms). atMs computed ms*1000*tscPerUs, which overflows int32 for the 1-3 s timeouts.
 REMOVES A:hdaTick/atMs TSC-tick timeouts and pageMapIdentity4k (int hdaBar) in os/hda.fs and os/hda_test.fs; replaced as above.

## Claims (tests)

    bash harness/multi/multi.sh --mode os gpu:edp1024_hdmi1920x1080 audio:display=1 | tee /dev/stderr | grep -Eq "^os +audio:display=1 +PASS"
    bash harness/multi/multi.sh --mode os audio:analog=alc256 | tee /dev/stderr | grep -Eq "^os +audio:analog=alc256 +PASS"

## Selftest of this exact set

PASS 2026-12-16 06:02:52 in selftest-A7-1216-060252

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
