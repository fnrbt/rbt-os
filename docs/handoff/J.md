# Track J: OS display / GPU driver (Intel takeover) / compositor

## What J owns
- os/: gpu_drv.fs, gpu_intel.fs, gfx.fs, font.fs (+ gen_font.py), intel_vbt.fs, gpu_virtio.fs, gpu_amd.fs;
  set B adds gpu_disp.fs, gpu_comp.fs, gpu_main.fs, comp_proto.fs, os/run-desktop.sh.
- scripts/: run_fake_gpu_vfio_user.sh, test_compositor.sh; set B adds test_os_desktop.sh,
  qmp_drive.py, screen_text.py.
- fakegpu/harness/: accept_os.sh, scanout_png.py, seeds/goldens in fakegpu/harness/reference/
  (os_compositor_*, os_desktop_*). The rest of fakegpu/ belongs to B/G*.
- Subsystems: Intel display takeover (GOP / firmware-lit pipes, double-buffered dirty-rect present,
  MSI flip-done ISR, Type-C, tiled modes); virtio-gpu 2D; GOP/BGA fallback; the GPU proc
  (compositor, console as a surface, client protocol); the milestone "usable desktop under stock QEMU".
- Not J's: intel_* modeset/hpd and gpu_out.fs (J2), GT/BO (J3), kernels (G4), kernel.fs/ap.fs/base.fs/proc.fs (L;
  J edits only the GPU lines, with L's approval), ipc.fs bufs (M), input.fs (T).

## Landed
- Earlier waves: TC takeover, compositor set 1, set 2 (see older wave reports).
- J/1214-213611-2444705 (wave 1214-221238-reland).
- J/1214-231639-3808800 = set A (wave 1214-233440): MSI-stub extra hook for J3, GGTT top-256 MiB
  reserve, GPU-proc wake flag + 20 ms output-service tick.

## Pending sets
None in the queue. Set B is NOT submitted; it is in handoff/J/overlay/ (see overlay/NOTES.txt).

## Unsubmitted work (handoff/J/overlay/)
Set B: the GPU proc owns the display. It runs detect + bind itself, holds no closures in globals,
and dispatches through direct calls (gpu_disp.fs). putc only appends to logRing, and the GPU proc
tails it into the console surface. Per-pid client rings. GPU_SET_BRIGHTNESS. J3's gtBoot moves
into the GPU proc. Also comp_proto.fs (protocol v1), the stock-QEMU desktop script, and its gate test.
- Submit with: `w checkout` a fresh overlay, copy the files, then `--after L,J2,J2b`. As of 03:30
  that meant L/1215-032756-2171213, J2/1215-015747-1303026 and J2b/1215-020643-1418019; use the
  current ids.
  Desc must include "REMOVES J3:gtBoot line in kernel.fs (moved into the GPU proc)". Tests: test_compositor.sh,
  test_os_desktop.sh. Hand R the check_all entry "os-virtio-desktop" (DEVICES virtio and bochs).
- Merge with J2 set 2 when it lands: in intel_hpd.fs mdBind, delete the assignments
  `gpuDoOutService/Enable/Disable/Retrain <- ...`, `gpuOutQuiesce <- ...` and
  `gpuOutModeCountHook/AtHook <- ...`, plus the closure decls in gpu_out.fs. Call directly instead:
  `mdHpdService ()` in gpuOutServiceMaybe (gpu_comp.fs), `mdShutdown ()` for quiesce,
  `mdOutModeCount o` / `mdOutModeAt o m f`, and `intelOutEnable/Disable/Retrain`. J2 agreed to all of this.
- J2b only swaps one line in mdBind (`mdInfoInit gpuPciDid`). It should 3-way-merge cleanly.

## Open bugs / findings (with evidence)
1. GPU-proc starvation without L's scheduler set. The ring-3 quantum is 20 ms, so every GPU-proc
   yield (T's ~1 ms rule) costs 20 ms. The first console drain then takes more than 300 s under
   fakegpu icount. Evidence: fakegpu/runs/J-b-comp4 (debug: stuck in conDrainQueued, n=576 preempts).
   With L's diff: J-b-comp6/7 PASS, worst latency 13 ms. Hence B must go --after L.
2. "WOPCM / GT wedged" in the Linux reverse check (J-b-tc1c, comp3, comp4, comp6). Every failing
   run loaded the STALE published libfakegpu_model.so (fakegpu/Native/.../publish, Dec 14 20:49):
   - tc1c through the published pin p9937c78;
   - comp3/4/6 because the overlay script ran with ROOT=$PWD (shared legacy path). See
     linux/backend.log "instance ... model <path>".
   On the source .so (1fd2861f), J-base-lap and J-b-comp7 PASS. Fixes: run overlay scripts as
   `b run bash -c 'ROOT=$PWD bash <overlay script>'` (the shadow root) with B_SO=source. G3 was
   replaying comp4. A clean check of "OS without GT init + source .so" is still open; a state
   without GT init is in fakegpu/runs/J-b-tc1c/fsc_state.json.
3. USB HID input was dead: nothing called usbKbdPoll/usbMousePoll/inputPtrPush. L's set LU fixes it.
   PS/2 works (QMP keys, typing echoes).
4. Storage lines (bdev/nvme/ahci/storage + storageInit) were deleted from shared by J3b's stale
   overlay. V3 restores them. Do not re-add them in B; the overlay files.txt/kernel.fs follow shared bb5b678.

## Next steps, in order
1. Rebase the overlay onto the current baseline: 3-way merge kernel.fs/ap.fs/files.txt. Rebuild:
   `tools/build/b path efi --files <files.txt with os/ -> overlay>`.
2. Test on top of L's pending diff (apply L's os/*.fs hunks locally):
   - test_compositor.sh, accept_os laptop, laptop+TC1, 4K xtiled, dual ytiled;
   - test_os_desktop.sh with UPDATE_GOLDEN=1 once, then compare.
   Use B_SO=source and the shadow ROOT.
3. Submit set B (see above). Send the B id to J2, J3 and L, and the check_all entry to R. J3 then
   switches gtStart to intelIsrExtraAddr/Len (drops the closure).
4. Line-atomic logging (coordinator + L approved, --after L). In base.fs, give each pid a
   256-byte line slot (pid 0 / AP idle: one slot per CPU). putc appends; on '\n' or 248 bytes it
   writes the whole line under one global lock to COM1 + logRing. putcFlushMine () runs in
   yield_/syncBlock/processExit (proc.fs, as L has them). Panic paths and putcSerial stay raw.
   Delete putcHook*. Ring-3 putc goes through the host proc's slot. L's umOff_MidLine can then go.
5. C1 (CPU compositor + new API), per the coordinator's 4 rules:
   - scanout fbs become GPU-proc BOs by handle (no physical addresses);
   - hostile-input validation;
   - premultiplied BGRA everywhere, and swBlend with G4's exact div255 math (specs/G4_KERNEL_ABI.txt);
   - fence wait with a per-frame timeout.
   Then:
   - implement protocol v1 (specs/COMP_CLIENT_API.txt = os/comp_proto.fs; typed msgs checked
     with compMsgOk);
   - window management: stacking, click-to-focus+raise, title-bar drag, bottom-right resize grip
     (CONFIGURE rate-limited to 1/frame), close box + Super+F4, decorations;
   - input routing: the GPU proc subscribes to T's input.fs rings in gpuStart (before producers
     start) and routes to the focused surface's owner as COMP_EV_*. KEY codes from T are HID usages,
     so translate them to evdev; pointer is surface-relative 24.8; no key-ups on focus out
     (the client synthesizes them);
   - cursor (HIDE_POINTER flag);
   - 2-window translucent demo + frame-time stat;
   - E's capture (specs/CAPTURE_PROTO.txt; rows already in comp_proto): CompGrant only on the
     kernel req ring, a copy of the composed draw buffer after present, VFR.
   Claims: a 2-window translucent demo on ADL-S/ADL-P (golden + Linux reverse check), the same on
   virtio-gpu, and a frame-time stat.
6. C2 (GT path): --after J3c (J3/1215-022604-1568734, gt_client.fs gtcOpenT/gtcAlloc/gtcGgtt/gtb*)
   and G4/1215-033110-2223184 (kernels 1-7). Decorations via G4's ids 10/11/12 (rrect_mask,
   blur_h/v_r8, squared-tent weights, refs in os/gk_ref.fs). Scanout BOs over 2 MiB are chunked,
   so fill them by GT only. At most 4 queued batches per client.
7. Linux-desktop-in-a-window (user goal, with H): H's VM display proc is a comp_proto v1 client.
   CONFIGURE maps to a virtio-gpu re-mode, CLOSE to the ACPI power button. H composites the guest
   cursor itself and sets HIDE_POINTER. H pools 3 BOs per surface (write only at bufRefs=1). Frames
   over 2 MiB need M to raise bufOrders to 13 (H asked M); the fallback is a chunked present
   (Fmt bit 8, J3's boOChunks layout).
8. Later: DG2 bind (agreed with J3):
   - gpuDetect accepts 8086:56A0-56A6 and sets intelIsDgfx=1;
   - no GMADR/stolen path on dGfx, since BAR2 belongs to J3 (LMEM);
   - the fb is a J3 LMEM BO (GT_BO_ALLOC LMEM|SCANOUT + GT_BO_GGTT);
   - add intelGgttMapF gfx phys pages flags (LM = bit 1);
   - the GOP fb in LMEM is adopted via J3's GT blit (G6 adds a DG2 GOP seed).
   Also: P's QUIESCE ring (acpiQuiesceRegister on a separate ring, mdShutdown, acpiQuiesceAck); and
   switch gpuFenceSignaled to gpuFenceDone (gpu_bo.fs now precedes gpu_drv.fs).
9. Milestone "usable desktop under stock QEMU": items 1-3 and 6 are done in B. Still open:
   4 (mouse + visible cursor) and 5 (typing into a compositor window), both C1 after L's USB HID (LU)
   and T's input rings.

## External inputs
- No firmware or downloads of J's own. Tests use stock /usr/bin/qemu-system-x86_64 + OVMF_CODE_4M.fd
  (desktop gate), and the fakegpu model .so / QEMU pinned by tools/build/b. Use B_SO=source until
  the published .so is refreshed.
- Linux reverse check: the harness default i915 args load GuC (adlp_guc_70.bin 70.49.4,
  tgl_huc.bin 7.9.3, adlp_dmc.bin v2.20) from the host's linux-firmware, via the harness.
- No remote-host usage by J.

## Handoff files (handoff/J/)
- overlay/: set B + comp_proto.fs, repo-relative paths, with NOTES.txt.
- specs/: COMP_CLIENT_API.txt (protocol v1, = comp_proto.fs), CAPTURE_PROTO.txt (E),
  GT_COMP_API.txt (J3 v2), G4_KERNEL_ABI.txt.
- tools/: gen_comp_proto.py (writes os/comp_proto.fs: `python3 -I gen_comp_proto.py os/comp_proto.fs`),
  jsync.sh/jrun.sh/jcomp.sh (J's local overlay/test helpers; paths are this host's).
