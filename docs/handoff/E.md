# Track E handoff — screen recording to H.264 (SW encoder now, Intel VDEnc later)

## Owned
- os/enc_proto.fs (generated: scripts/h264/gen_enc_proto.py), kind range 0x0D00-0x0DFF (granted by K; K adds registry row in its K3 set — do not add it yourself).
  EncOpen 0x0D01, EncFrame 0x0D02, EncClose 0x0D03, EncOpenReply 0x0D10, EncEvBits 0x0D40, EncEvEnd 0x0D41, RecEvDone 0x0D60.
- os/h264enc.fs: CPU H.264 encoder (Constrained Baseline, I16x16 + chroma DC, P_L0_16x16 full-pel diamond, P_Skip, CAVLC, VUI BT.709 limited, cropping) + BGRA->NV12 CSC (bgraToNv12; formulas = G4's bgra_nv12 kernel id 8, bit-exact).
- os/cap_stub.fs: compositor-side capture stub implementing J's capture protocol (CompGrant/CompCaptureStart/Stop, frame events with buf handle + pts + damage) with a scripted scene (golden copy: harness/h264/scene.py).
- os/enc_svc.fs: encoder service proc (single session, sw backend; picks backend; VDEnc slot reserved).
- os/mp4mux.fs + os/recorder.fs: recorder proc, writes screen.h264 (Annex-B) and screen.mp4 via VFS/JFS (NVMe test JFS partition).
- harness/h264/{enc_host_main.fsx,enc_host.sh,check_stream.py,scene.py,jfs_extract.py,verify_rec.py}, scripts/h264/{test_record.sh,gen_enc_proto.py}.

## Landed
- Nothing. No pending wave sets either.

## Unsubmitted work
- handoff/E/overlay/ (see NOTES.txt there). Shared-file edits are patches: storage.fs.patch (V approved: list V in --desc, --after V5 and M's U4, then w rebase; replace V's kernel line, keep V's comment, no second storageInit), kernel.fs.patch, files.list.diff.
- Capture protocol rows live in J's comp_proto.fs (J's set); cap_stub depends on it.

## Open bugs
1. Chroma wrong (PSNR-UV ~6 dB; decoder UV saturates to 255 from chroma block 1 onward; host recon != decoder). Cause: chromaDcBlk used samples adjacent to each 4x4 block inside the MB instead of the MB's top row/left column (8.3.4). FIXED in overlay h264enc.fs, NOT yet rebuilt/tested. If drift remains, compare Q/U recon dumps (enc_host_main.fsx frames 0-1) with ffmpeg decode.
2. SW encode too slow under TCG: 320x240 ~5-7 s/frame -> capture stub drops (17 frames kept of 918). Options: run with KVM; lower test size (e.g. 160x128) / fps; add a test-only "no drop, consumer-paced" capture flag (would need J's agreement); speed up motionSearch/SAD (largest cost).
   verify_rec PSNR mapping uses pts->scene frame index, which is correct with drops.
3. test_record.sh does not yet verify screen.mp4 (add jfs_extract of screen.mp4 + ffprobe frame count + decode equality with .h264).
4. fsc gotchas hit: hex literals >= 0x80000000 sign-extend / > 32-bit don't parse (use ((1 <<< 40) - 1)); `f a -1` = (f a) - 1; struct int64 fields need int/int64 conversions; `done` is a reserved word.

## Next steps (in order)
1. Rebuild EFI from E-dev.files.list (tools/build/b path efi --files ...); run harness/h264/enc_host.sh (expect recon == decoder for all 24 frames) and scripts/h264/test_record.sh virtio (expect PSNR-UV >= 32).
2. Fix frame-count/speed (bug 2), add MP4 verification (bug 3), run `std` variant too.
3. Wave submit: new files + patches + os/files.txt lines; --after J's comp_proto set, V5, M U4; claims harness/h264/enc_host.sh, scripts/h264/test_record.sh virtio|std; w selftest.
4. After M3: bufCapStrict + bufGive/bufShare for frame/bitstream bufs (bufs > 2 MiB need bufOrders 13). After M4: handle-mode VFS_WRITE instead of recWrite copy chunks.
5. GPU NV12: G4 overlay handoff/G4/overlay (was trackG4/comp/ov2; G4 pending set G4/1215-033110-2223184) (os/gkp_comp.fs, gk_ref.fs, gk_test.fs; id 8 GKC_BGRA_NV12; needs J3c). API: kid = gtcKLoadPkg rr cid (gkpCompById GKC_BGRA_NV12); m = gtbNew cid rr 0; gtbKernel m 0 kid 3 X Y RW RH; gtbKSurf m 0 0 yBo off pitch 4 W H til; gtbKSurf m 0 1 uvBo off pitch 4 W (H/2) til; gtbKSurf m 0 2 srcBo off pitch 2 SW SH til; gtbKParam m 0 0 srcX; gtbKParam m 0 1 srcY; f = gtbSubmit m 1 rr; gttWait rr f. X,RW %4, Y,RH even. Keep CPU fallback. G4 offered a 2:1 NV12 box downscale (I asked for it, low priority).
6. VDEnc backend (enc_vdenc.fs) via J3d GT_BO_IMPORT/GT_BO_VA/GT_EXEC on vcs0 (non-privileged PPGTT batch; privileged LRIs dropped; bufs must be granted to GT proc). Follow iHD codechal_vdenc_avc.cpp ExecutePictureLevel/SliceLevel (trackG7/dl/media-driver-src) and G7's trace (G7 will drop one IDR + one P trace in scratchpad/trackG7/trace/). Status SRMs: 0x1C08A0 bytecount, 0x1C08A4, 0x1C08BC, 0x1C0954, 0x1C08B4/B8 after MI_FLUSH_DW. Source NV12 may be linear; recon/ref must be Y-major tiled.
7. Intel tests on ADL-S/ADL-P with Linux strict dmesg PASS + HWLINT 0.

## External inputs
- ffmpeg/ffprobe on host (verification). iHD media-driver 26.1.2 source (G7's download) for VDEnc. x264 tables.c (handoff/E/docs/hw-refs) only for regenerating CAVLC tables (docs/gen/cavlc_tables.py). No firmware needed for SW path.

## Docs copied
handoff/E/docs: CAPTURE_PROTO.txt, esync.sh, gen/ (table generator), hw-refs/ (x264 tables, iHD mhw g12 headers), rec1_verify.txt + rec1_serial_excerpt.txt (evidence for bugs 1-2).
