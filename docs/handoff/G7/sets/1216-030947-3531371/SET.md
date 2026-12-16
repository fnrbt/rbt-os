# Wave set G7/1216-030947-3531371

- status: PENDING (queued); never gated
- submitted: 2026-12-16 03:09:47
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 13 changed

## Description

G7: H.264 (AVC) hardware encode in the fakegpu VDBox (MFX + VDEnc), CQP, judged by real iHD 26.1.2 + ffmpeg 8.0.1 h264_vaapi in the Linux guest. New fakegpu/Core/Media/{AvcTables,AvcBits,AvcEnc,Vdbox}.fs + DERIVED.md: F# AVC encoder (I/P slices, intra 16x16/4x4/8x8, motion search, CAVLC + CABAC, deblocking, multi-slice) driven by MFX_PIPE_MODE_SELECT/SURFACE/PIPE_BUF/IND_OBJ/AVC_IMG/SLICE/REF_IDX/PAK_INSERT + VDENC_* state; VDENC_WALKER_STATE encodes the slice into the PAK-BSE buffer, writes recon (Tile-Y/X/linear) and the engine-relative MFC status regs iHD reads (0x8A0 bytecount, 0x8A4, 0x8BC QP sum, 0x954 slices, 0x8B4/0x8B8, 0x8D0, 0x868). Commands decoded by opcode (shared CmdTable misnames 0x7000/0x7100 as MFX_VP8_PIC_STATE; G3d fixes the table, no --after needed). B slices / decode / HuC BRC report unimplemented. Cs.fs (G3 ACKed): (1) CmdFlag=4 video commands routed to Vdbox.exec + optional FAKEGPU_MEDIA_TRACE hook; (2) privileged(): CS GPRs (engine base + 0x600..0x67F) are user-writable on ALL engines. The r >= 0x130000 catch-all made vcs GPRs privileged and dropped iHD's completion-counter LRM/LRI/MI_MATH (iHD: 'Failed to map output buffers: 24'). Gen12 has no i915 SW cmd parser; every parser allowlist (hsw_render_regs, gen9_blt_regs) includes CS_GPR 0..15; IGT gem_ctx_isolation treats CS_GPR as nonpriv on all classes. New Tests.fs testVcsGprNonpriv: vcs0 PPGTT batch LRI GPR0 (absolute) + GPR4 (remap) written, RING_TAIL dropped (core tests 760/0). Harness: fakegpu/media/{build.sh,vaprobe.c} (pinned userspace, R's b component 'media'), fakegpu/multi/media/{host.sh,guest.sh,check.py}: cases probe + cqp-i26/ip26/ip18/ip40/cavlc/cbp/high/gop4; PASS = strict -xerror decode, frame count, PSNR-Y floor per QP, SPS/PPS/slice headers + QP + profile + entropy match, i915 strict verdict. Guest gets -cpu max (Ubuntu libigdgmm uses SSE4.1 pinsrq). Selftest: media:all 9/9 PASS, i915 verdict PASS.

## Claims (tests)

    harness/multi/multi.sh --mode linux media:all

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

selftest-G7-1216-024902:
    02:50:03 +   61s  selftest: BUILD FAILED: (see log) -- see /home/dave/Dev/fsc/.cache/wave/waves/selftest-G7-1216-024902/selftest/build.log; every claim/item that pins a failed or different build FAILS

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
