# Wave set W/1216-054420-1932601

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 05:44:20
- base baseline: bb196637c4a278ac
- --after: (none)
- files: 2 changed

## Description

W: webcam Linux verdict fixes. (1) The multi hook has no host control channel, so the b751 privacy-shutter round-trip can't run there; uvc_verdict.py --no-hostctl drops only that requirement and the hook passes it (first run of the hook: c270 PASS, b751 PASS after this). (2) dmesg-strict accepts 'uvcvideo ... Failed to resubmit video URB (-1)': by design of Linux v7.0 uvc_video.c:1849-1864, stop_transfer poisons the URBs so a pending async copy work's resubmit (uvc_video.c:1292-1311) fails with -EPERM (urb.c:785). It is timing-dependent at STREAMOFF and seen by A's selftest on b751. Only -1 is accepted.

## Claims (tests)

    bash fakeusb/harness/wave_test.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
