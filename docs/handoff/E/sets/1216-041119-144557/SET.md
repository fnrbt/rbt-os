# Wave set E/1216-041119-144557

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:11:19
- base baseline: 470ab75238b84a7a
- --after: J V5 U4
- files: 17 changed

## Description

E set 1: encoder protocol (enc_proto, K3 hdrs 0x0D00-0x0DFF), CPU H.264 encoder (CBaseline CAVLC I16x16/P16x16/skip), enc_svc, MP4 muxer, recorder proc writing MP4 via the test JFS VFS ring; storage.fs exposes storageInitOut (VFS ring pair out; storage.fs change agreed with V); kernel.fs creates recVfsRing + recBoot (fw_cfg opt/fsc/record gated). Tests: host encoder bit-exact vs ffmpeg + PSNR; OS virtio record 30 frames, MP4 decode/pts checked.

## Claims (tests)

    bash harness/h264/enc_host.sh
    bash scripts/h264/test_record.sh virtio

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
