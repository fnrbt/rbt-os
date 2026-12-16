# Wave set A3/1216-055006-2354807

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:50:06
- base baseline: 409b335d44f37d42
- --after: A2 M3 L
- files: 3 changed

## Description

A3 (after A2, M3, L; La carries LF's timer re-arm): HDA audio bufs as capabilities (M3). Driver proc registers as reader of the fill rings, client of done/status rings (ringSetReader); every buf hand-off is ringSendBuf (released by the sender if the ring is full) and every received buf is bufTake'n before use; both procs call bufCapStrict (). The driver now lets go of client bufs still queued on a stream's fill ring when it stops (stFlushFill) instead of the client reading back bufs it had given away. os_check.py: new check that neither audio proc logs any [BUFCAP] line (implicit or STRICT). Messages (msgAlloc, intel_audio display link) are not bufs: unchanged.
 REMOVES A:hda_test.fs no longer reads back capture bufs it gave to the driver from audFillRing 1 (the driver flushes them on stop), same owner.

## Claims (tests)

    bash harness/multi/multi.sh --mode os gpu:edp1024_hdmi1920x1080 audio:display=1 | tee /dev/stderr | grep -Eq "^os +audio:display=1 +PASS"
    bash harness/multi/multi.sh --mode os audio:analog=alc256 | tee /dev/stderr | grep -Eq "^os +audio:analog=alc256 +PASS"

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
