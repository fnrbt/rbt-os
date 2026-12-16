# Wave set W.3/1216-102557-1860294

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:conflict (applied after earlier sets): fakeusb/harness/run_os_uvc.sh: deleted in the candidate; os/uvc.fs: deleted in the candidate  [/home/dave/Dev/fsc/.cache/wave/waves/1216-111229/conflicts/W.3]
- submitted: 2026-12-16 10:25:57
- base baseline: a26be21a6c7911b1
- --after: W.2 RC.22
- files: 2 changed

## Description

W.3 (track W; replaces W.3/1216-055317 for the RC.22 int<bytes> flag day and folds in the unsubmitted W.4; after W.2 and RC.22): os/uvc.fs on int32 + the OS layer. Port: buf handles are BufH; buf bytes go through KPtr via bufAddrK/bufAtK + kRd*/kWr* with int<bytes> offsets (RC.22, scripts/retype_offsets.py, REVIEW lines checked: all are byte offsets); the USB setup packet (wIndex<<32) is int64, written with kWr64 at request +16; iso results (actual | cc<<32) are read as int64; timed waits use syncUs; stream timing uses nowUs (os/time.fs), so uvc.fs no longer touches the TSC. Rings and msgs stay int (M6). Fixes found with the Chicony B751 (RGB + IR, two video functions): (1) probe/commit length per streaming interface from the bcdUVC of its own video function (uvcVsBcd), since the RGB function stalled the 48-byte probe that the IR function's bcdUVC gave; (2) 8-bit grey GUIDs Y8 and D3DFMT_L8 (IR cameras) are reported as Y800, as Linux uvcvideo maps all three to GREY; (3) the per-stream verdict wait is 120 s (was 20 s), since the cooperative sink took over 20 s to judge a 640x360 stream. fakeusb/harness/run_os_uvc.sh: MODEL_ARGS passthrough to the camera model (e.g. --verbose logs every STALL). Local run of the pre-RC.22 version of this file (master+L+LS+LU+W.2+RC..RC.15): C270 TEST PASS 24/24 bit-exact; B751 TEST PASS streams=2/2 (YUY2 320x180, Y800 640x360), torn 0, dup 0, badbytes 0, model PASS stalls=0.  REMOVES W.2: its own int-typed uvc.fs lines (raw ptrRead8/ptrWrite8 buf access, memzero, bufRelease on int handles, the 64-bit setup value at +16 now via kWr64, tscPerUs*1000*ms sync timeouts).

## Claims (tests)

    CAMS="c270:2" bash fakeusb/harness/run_os_uvc.sh
    CAMS="b751:8" TIMEOUT=400 bash fakeusb/harness/run_os_uvc.sh

## Selftest of this exact set

PASS 2026-12-16 10:25:48 in selftest-W.3-1216-090022 (note: tested with since-landed dep(s) )

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
