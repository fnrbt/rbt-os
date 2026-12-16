# Wave set G7.2/1216-102918-1921625

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:29:18
- base baseline: 1c9fcd16f43a502c
- --after: G7
- files: 8 changed

## Description

G7.2 (after G7): AVC VDEnc CBR/VBR through HuC bitrate control, judged by iHD 26.1.2 + ffmpeg h264_vaapi -rc_mode CBR/VBR.
REMOVES G7:fakegpu/Core/Media/Vdbox.fs: my own G7 insert() start-code scan and private BitReader are replaced by AvcHdr.BitReader and the full slice-header rewrite (same track, intended).
(1) New fakegpu/Core/Media/Huc.fs: HUC_PIPE_MODE_SELECT/IMEM/DMEM/IND_OBJ/VIRTUAL_ADDR/STREAM_OBJECT/START on the VDBox; engine-relative HUC_STATUS (+0x2000) and HUC_STATUS2 (+0x23B0; bit 6 VALID IMEM LOADED set by HUC_IMEM_STATE only when the HuC is authenticated, GEN11_HUC_KERNEL_LOAD_INFO bit 0, cleared at the end of the workload). HLE of the AVC BRC kernels iHD loads by descriptor (codechal_vdenc_avc.h: 4 init/reset, 5 update; DMEM layouts codechal_vdenc_avc_g12.cpp BrcInitDmem/BrcUpdateDmem): init reads rate/VBV/fps/GOP/QP range into firmware-private state in the history buffer (region 0); update accounts the previous frame (FrameByteCount) against the VBV model, picks the frame QP (per-type complexity model, GOP I:P split, steer to the initial VBV fullness, +-6 step, [MinQP,MaxQP]) and copies the image-state SLBB (region 3, UPD_SLBB_Size) to region 6 with VDENC_IMG_STATE QpPrimeY set. HUC_STATUS bit 31 (re-encode) never set: single pass.
(2) New fakegpu/Core/Media/AvcHdr.fs + Vdbox.fs: the VDEnc PAK re-emits slice-header inserts (SliceHeaderIndicator) with its first_mb_in_slice and slice_qp_delta (coded QP = VDENC_IMG_STATE QpPrimeY in VDEnc mode), walking the header with the SPS/PPS from the stream's parameter-set inserts; the packed header's trailing cabac_alignment_one_bits are re-emitted by the PAK. CQP output is unchanged (identity rewrite).
(3) Cs.fs regAddr (G3 ACKed): CS-relative (DW0 bit 19) offsets cover the engine's 16 KiB MMIO range, mask 0xFFC -> 0x3FFC. iHD IsRelativeMMIO masks with M_MMIO_MAX_RELATIVE_OFFSET 0x3FFF (mhw_mi_g12_X.h / mhw_mmio_g12.h) and SRMs HUC_STATUS2 as relative 0x23B0 (vcs0 0x1C23B0); i915's RING_* relative offsets (< 0x1000) are unaffected. Tests.fs testVcsGprNonpriv: + SRM-remap of HUC_STATUS2 (core tests 761/0).
(4) DERIVED.md: slice-header rewrite, HuC/BRC model, CS-relative range. host.sh: media:rc alias (cbr+vbr).
Local: cqp-ip26, cqp-cavlc PASS (unchanged); cbr 413k / vbr 426k vs 400k target (+-15%), 30/30 frames strict decode, PSNR-Y min 39.8 dB; i915 verdict PASS.

## Claims (tests)

    harness/multi/multi.sh --mode linux media:cqp-ip26+cqp-cavlc+cbr+vbr

## Selftest of this exact set

PASS 2026-12-16 10:28:07 in selftest-G7.2-1216-090653

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
