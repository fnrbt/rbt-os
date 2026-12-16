# Wave set I2/1215-211311-2577831

- status: PENDING (queued); never gated
- submitted: 2026-12-15 21:13:11
- base baseline: 6165b0b6d9453c4d
- --after: (none)
- files: 5 changed

## Description

I2 (track I, model side of the offloads work agreed with N2): Linux-judged hardware offloads on the I226 model. Model (fakenic/Core/Igc.fs): offload accounting in the summary line - tso=<superframes>/<segments> txcsum rxcsum rxhash rxq=q0,q1,q2,q3 (before lint=, which stays last). Harness: fakenic/harness/get_iperf3.sh fetches pinned Ubuntu iperf3 3.20-2 + libiperf0 + libsctp1 debs (apt-get download, each in a fresh dir, sha256-checked) into .cache/fakenic/iperf3; run_igc.sh runs a host iperf3 server and puts iperf3 (+libs, libgcc_s) in the guest; igc_guest.sh new tests 'offload' (ethtool -k; iperf3 both ways with all on; ethtool -K tx/rx/tso/gso/gro/sg/rxhash off -> ethtool -k must show off, sha-checked bulk + iperf3 on software paths; back on -> bulk) and 'rss' (ethtool -l/-x/-n, iperf3 -P 4 -R, per-queue rx counters); igc_verdict.py judges both (ethtool states, content, iperf3 results, model tso>0/txcsum>0/rxcsum>0, >=2 RX queues used, RETA present, model rxhash>0; rss SKIPs with 1 CPU). run_igc.sh default TMPDIR moves from my scratch dir to fakenic/runs/.tmp (REMOVES I: the scratch TMPDIR line). Verified q35 -smp 4: all PASS, strict dmesg clean, lint=0; on-tx=213 on-rx=1470 off-tx=128 off-rx=860 Mbit/s; model tso=24600/383998, rxq spread over 4 queues. Independent of the pending I set (separate track id).

## Claims (tests)

    bash -c 'MODEL_SO=$(tools/build/b path native:fakenic/Native | tail -1) SMP=4 MACHINE=q35 TESTS="link ethtool net bulk offload rss stats" NAME=offload-claim bash fakenic/harness/run_igc.sh'

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
