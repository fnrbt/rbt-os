# VDBox AVC encode model: derived behaviour (track G7)

The model must encode the way the hardware is programmed and produce a valid
H.264 stream. Its output is not bit-exact with ADL silicon, because Intel's
mode-decision and rate heuristics are not public. Each behaviour below is
derived from a source (iHD 26.1.2, the gen12 mhw hwcmd headers, ITU-T H.264)
rather than measured on hardware.

## Bitstream assembly

| Behaviour | Source / reasoning |
|---|---|
| `MFX_PAK_INSERT_OBJECT` payload. The data dwords are stream bytes in memory order: dword byte 0 is the first stream byte. DataBitsInLastDW gives the valid bits of the last dword (0 means 32). DataByteOffset skips leading bytes. | iHD `AddMfxPakInsertObject` copies the packed header bytes into the command (MOS_SecureMemcpy) and sets `DataBitsInLastDW = bitSize % 32` (or 32). |
| Inserts and slice data concatenate at bit level. There is no implicit alignment between them. | The slice header insert ends mid-byte and slice data follows directly (cabac_alignment_one_bit / CAVLC MB data). |
| With EmulationFlag set, emulation prevention runs on the insert from byte SkipEmulByteCount onwards. The zero-run state carries across insert/slice boundaries. | hwcmd: "hardware will handle a start code prefix crossing the boundary between insertion commands". |
| SliceHeaderIndicator inserts in VDEnc mode: first_mb_in_slice is rewritten to the slice start from MFX_AVC_SLICE_STATE DW4. | iHD packs `first_mb_in_slice = 0` when VDEnc is enabled ("PAK only gets this command at the beginning of the frame for slice position X=0,Y=0. It internally generates the header"). |
| BitstreamStartReset rewinds the write position to the PAK-BSE buffer start. | hwcmd BITSTREAMSTARTRESET. |
| The write position is reset at MFX_PIPE_MODE_SELECT. Slices and inserts then append sequentially from MFX_IND_OBJ_BASE_ADDR_STATE PAK-BSE base + 0. Writes stop at the PAK-BSE upper bound. | iHD leaves MFX_AVC_SLICE_STATE DW7 (IndirectPakBseDataStartAddressWrite) at 0 for encode and programs the picture-level state per frame. |
| Slice data is always emulation-prevented. | MFX_AVC_SLICE_STATE DW6 Emulationbytesliceinsertenable is always 1 from iHD. |
| cabac_zero_word appended after the last slice when DW6 Cabaczerowordinsertionenable=1. Count k per 7.4.2.10 / 9.3.4.6, RawMbBits=3072. | H.264 7.4.2.10. |

## Encode decisions (the model's own, within what is programmed)

| Behaviour | Note |
|---|---|
| MB types: I_16x16 (4 modes, plus chroma DC/H/V/plane). P slices also use P_L0_16x16 and P_Skip. Intra MBs are allowed in P slices. | Within the VDEnc AVC tool set. 4x4 / 8x8 intra and sub-partitions are not used (legal choices). |
| QP: every MB uses SliceQP (MFX_AVC_SLICE_STATE DW3) and mb_qp_delta = 0. | CQP. Rate control (MB-level QP) arrives with BRC. |
| Motion search: predictor candidates, full-pel diamond (+-64), half/quarter refinement. Cost = SAD + lambda * mvd bits, with lambda = round(0.85 * 2^((QP-12)/6)), at least 1. | Any MV in range is legal. VDEnc's search is HME-assisted and not reproducible. |
| transform_size_8x8_flag is coded as 0 when Transform8x8 is enabled in MFX_AVC_IMG_STATE. | 8x8 transform is optional per MB. |
| Quantisation: flat (no scaling matrices). Rounding is 1/3 intra and 1/6 inter (JM-like). | MFX_QM/FQM states are latched but not applied. iHD sends flat matrices for CQP without a custom QM. |

## Reconstruction and references

| Behaviour | Source |
|---|---|
| Recon is exactly the decoder's reconstruction (8.3/8.4/8.5), deblocked per 8.7 after the last slice of the picture (DW6 IsLastSlice, or the slice reaching the last MB). | Needed: the recon is the next frame's reference. Verified byte-exact against ffmpeg's decoder on I/P, CAVLC/CABAC, multi-slice and dbk on/off. |
| Recon goes to MFX_PIPE_BUF_ADDR_STATE PostDeblocking (DW4/5) when PostDeblockingOutputEnable is set, otherwise PreDeblocking (DW1/2), in the MFX_SURFACE_STATE id 0 layout. | MFX_PIPE_MODE_SELECT DW1 bits 8/9. |
| The reference for L0[0] comes from MFX_AVC_REF_IDX_STATE entry 0 frameStoreID (bits 1..4) to MFX_PIPE_BUF_ADDR_STATE reference picture DW19+2*id, read with the recon surface layout. | iHD AddMfxAvcRefIdx / MFX_PIPE_BUF_ADDR. |
| The source is VDENC_PIPE_BUF_ADDR_STATE OriginalUncompressedPicture (DW10/11; FwdRef0 is DW22/23, per the iHD trace) with the VDENC_SRC_SURFACE_STATE layout in VDEnc mode. Otherwise it is MFX DW7/8 with MFX_SURFACE_STATE id 4. Samples beyond the surface are edge-replicated up to the MB-aligned size. | |
| Tiling: legacy TileY (128B x 32 rows, 16B OWord columns), TileX and linear, per TiledSurface/TileWalk. | Gen12 (pre-12.5) tiling. |

## Status registers (offsets from the VDBox engine base; mhw_mmio_g12.h)

| Register | Value after each slice |
|---|---|
| MFC_BITSTREAM_BYTECOUNT_FRAME 0x8A0 | Bytes written to the PAK-BSE buffer since the picture start, inserts included. iHD reports bitstreamSize = this (+0) and ffmpeg copies that many bytes. |
| MFC_BITSTREAM_SE_BITCOUNT_FRAME 0x8A4 | Slice-data bits of the picture. |
| MFC_BITSTREAM_BYTECOUNT_SLICE 0x8D0 | Bytes of the last slice. |
| MFC_QP_STATUS_COUNT 0x8BC | Bits 0..23: sum of MB QPs. iHD reports AverageQp = this / MBs. |
| MFC_AVC_NUM_SLICES 0x954 | Slices so far in the picture. |
| MFC_IMAGE_STATUS_CTRL 0x8B8, MFX_ERROR_FLAG 0x800 | 0: no panic, one pass, no errors. |
| MFX_MB_COUNT 0x868 | MBs coded so far. |

## Not modelled (reported as gt_unimplemented_cmd + engine hang)

- B slices.
- Non-AVC standards, decode (MFD), HuC (HUC_START) and SFC.

## Completion counter and GPRs

After the status SRMs iHD runs, from the (non-privileged) user batch: LRM GPR0 <- status+0,
LRI GPR4 = 1, MI_MATH ADD, SRM GPR0, MI_ATOMIC ADD on status+0. The command-streamer GPRs
(engine base + 0x600..0x67F) are therefore user-writable on every engine, as on real
hardware (they are not in the privileged MMIO range even though vcs sits above 0x130000).
Dropping these writes leaves the counter stale; iHD then fails vaMapBuffer on the coded
buffer ("Failed to map output buffers: 24").
Evidence: Gen12 has no i915 software command parser (i915_cmd_parser.c runs on Gen7 and
Gen9 BCS only), so hardware is the only gate. Every register allowlist that parser has
includes GEN8_RING_CS_GPR 0..15 (hsw_render_regs, gen9_blt_regs), and iHD issues these
writes from user batches on real ADL VCS.
