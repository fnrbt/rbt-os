# Wave set A5/1216-054039-1845292

- status: PENDING (queued); never gated; HELD in the merge queue: R 12-16 08:5x: FLAGDAY held until resubmitted --after RC.22 (coordinator); auto-released then
- submitted: 2026-12-16 05:40:39
- base baseline: 13962dcf8b16d6e9
- --after: A3 RC
- files: 2 changed

## Description

A5 (track A, after A3 and RC's R0-addr): int32 port of the HDA driver and its test client onto os/addr.fs. It changes no behaviour under fsc.
- os/hda.fs:
  - The controller BAR is a MmioBase and all register access goes through mmioRd/mmioWr*.
  - The driver's own pages are KPtr (hdaMem tables, CORB/RIRB, DMA position buffer, MSI flag page, per-stream BDL and ring pages).
  - The BDL page and ring page now sit in 64-bit pointer slots of the table (tgK/tsK).
  - Device DMA addresses come from dmaOfKva and are split with hdaDmaLo/hdaDmaHi.
  - The unsolicited-response queue packs its 64-bit entries through tgL/tsL.
  - The BAR is read as a 64-bit value.
  - hdaMask32 = int 0xFFFFFFFFL: a no-op on a 32-bit int, and the old zero-extension under fsc.
  - Client bufs go through bufAddrK (bufH h); status fields are written with kWr64.
  - The proc's own GC context comes from ctxSelfK. Before, it was read through procDesc/procCtxPtr.
- os/hda_test.fs: pattern fill and check through bufAddrK/kRd16/kWr16; ctxSelfK.
- Left as int, as OS_TRACKS.txt says: rings, msgs (ELD bytes in the display msg), and the core int APIs at their boundary (memzero, memCopy, igcWriteStub, idtSetEntry, pageMapIdentity4k, WaitFlag, gcAccount/gcStatAt, sync timeouts in TSC ticks).
- intcat: the only rows left are names for stream/period indices and the msg.
 REMOVES A:os/hda.fs and os/hda_test.fs raw-address lines (hdaMask32 = (1 <<< 32) - 1, ptrRead64/ptrWrite64 on hdaMem/hdaCorb/posbuf/BDL, the procDesc/procCtxPtr ctx reads); they are replaced by the typed versions above, all in my own files.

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
