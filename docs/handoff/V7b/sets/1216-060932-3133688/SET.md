# Wave set V7b/1216-060932-3133688

- status: PENDING (queued); never gated
- submitted: 2026-12-16 06:09:32
- base baseline: a61e675c7f2e5a7e
- --after: V7
- files: 3 changed

## Description

V7b (track V, after V7; for J3/WF/BT): firmware service client split into os/fwclient.fs, right after os/proc.fs in os/files.txt, so drivers that compile before the storage stack (GT/GuC, Wi-Fi, BT) can call it. fwclient.fs: protocol constants (FW_KIND_*, FWQ_*, FWR_*, FW_* status), fwRing/fwRingLock/fwPostLock/fwLockInit/fwsvcRing, fwClientOpen, fwTagSeq, fwLoad (moved verbatim from fwsvc.fs except: proc sync with its timeout instead of bdevSyncFor (sync times out on master), tscPerUs instead of bdevTscPerUs, a local byte copy instead of bdevCopy, tag mask (1<<<32)-1). os/fwsvc.fs keeps the service side, no behaviour change. API unchanged: fwClientOpen () / fwLoad reply name timeoutUs. J3 ran its GuC set on this draft: gt:adlp 31/31 with GuC firmware loaded through fwLoad from a FAT32 AHCI disk. REMOVES V7:fwsvc.fs protocol constants, request ring and client (fwClientOpen/fwLoad), moved to os/fwclient.fs.

## Claims (tests)

    bash scripts/storage/test_storage.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
