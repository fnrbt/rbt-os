# Wave set A6/1216-055947-2813371

- status: PENDING (queued); never gated; HELD in the merge queue: R 12-16 08:5x: FLAGDAY held until resubmitted --after RC.22 (coordinator); auto-released then
- submitted: 2026-12-16 05:59:47
- base baseline: 634da45f9fe4444f
- --after: A5 A2 RC.2
- files: 3 changed

## Description

A6 (track A, after A5, A2, RC.2): second step of the int32 port of the HDA driver, using RC's follow-up helpers. Behaviour-neutral under fsc.
- os/hda.fs:
  - Uses dmaLo32/dmaHi32 (RC.2) in place of A5's local split helpers.
  - The driver's own pages use kZero/kCopy instead of memzero/memCopy on int casts (BDL/ring setup, period refill/silence, capture copy-out).
  - Raw addresses for core int APIs (igcWriteStub, idtSetEntry, WaitFlag, gcAccount ctx) go through kRaw (RC.2).
  - ELD bytes in the display-audio msg are read through kRd8 on kptrOf (msgPayload m), so there is no "m + 8" msg-layout arithmetic.
- os/intel_audio.fs: the ELD copy into the reply msg uses kWr8 on kptrOf (msgPayload m) (was ptrWrite8 (m + 8 + 20 + i)).
- Msg payload pointers come from one local helper per file (hdaMsgK/adMsgK), until M6.
 REMOVES A:raw-int address lines in os/hda.fs, os/hda_test.fs and os/intel_audio.fs (A5's hdaDmaLo/hdaDmaHi, memzero/memCopy on int casts, ptrWrite8/ptrRead8 on m + 8 + 20); replaced by the typed forms above.

- os/hda_test.fs: GC context via kRaw (ctxSelfK ()).
- A7 follows, after RC.5: the timed waits move to syncUs (RC.3) and the BAR mapping to mmioMapRange (RC.5). The RC.3..RC.5 chain does not compose with L yet (os/proc.fs).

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
