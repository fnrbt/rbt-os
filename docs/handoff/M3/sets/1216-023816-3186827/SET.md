# Wave set M3/1216-023816-3186827

- status: PENDING (queued); never gated
- submitted: 2026-12-16 02:38:16
- base baseline: 0cefc3c3edd8b752
- --after: M2
- files: 6 changed

## Description

M3 (track M): buf capabilities + large bufs + bufcap gate item. (1) Capabilities (coordinator directive): handles = (gen<<12)|idx with a random 19-bit generation (xorshift seeded by rdtsc), bufMax 4096; every reference has an owner (holder table outside the GC heaps; identity = spawn serial). API: bufGive h pid / bufShare h pid (bufGiveTo/bufShareTo by serial), bufTake h, ringSetReader rb + ringSendBuf rb h / ringRecvBuf rb, bufReclaim. bufAddr/bufAt/bufSetLen/bufMetaSet/retain/release check the caller holds the buf or was given it; forged/stale handles are rejected and counted, never dereferenced. Audit mode by default (a violation = logged implicit transfer, "[BUFCAP] implicit"); a proc that calls bufCapStrict() is denied ("[BUFCAP] STRICT", fails the gate); bufCapMode 2 = enforce everywhere (flipped once the audit reads 0). Pending grants are swept at proc exit. (2) Large bufs: bufOrders 13 (16 MiB contiguous runs, pool cache bounded per order); above 16 MiB or with no run, a scatter list of 2 MiB chunks behind one handle (max 1 GiB). Accessors bufChunks / bufChunkAddr / bufChunkBytes / bufIsContig / bufPageAddr / bufSpan; bufAddr = 0 for a scatter buf; bufCopy / bufFill / bufMapUser are chunk-aware. (3) check_all.sh item bufcap-audit (scripts/bufcap_audit.sh over the run's OS logs: FAIL on [BUFCAP] STRICT, note = implicit counts). Claimed test: scripts/mbench_check.sh now also checks phase 10 (forged handle denied, give+take, stale handle dead, untaken grant swept, no leak) and phase 11 (8 / 32 / 100 MiB single-handle bufs: fill, copy across chunk ends, chunk walk, all pages back) and no STRICT line. selftest PASS selftest-M3-1216-020714.

## Claims (tests)

    bash scripts/mbench_check.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
