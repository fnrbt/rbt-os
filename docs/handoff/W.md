# Track W: USB Video Class webcam (fakeusb model + OS UVC driver)

## Owned
- fakeusb/: the whole tree.
  - Core/: an F# UVC camera model with two profiles:
    - Logitech C270, external and hotpluggable;
    - Chicony B751-style built-in camera (RGB + IR as two video functions, privacy switch).
    - Stream.fs: iso + bulk with payload headers (FID/EOF/PTS/SCR); MJPEG/YUYV/GREY plus a test pattern.
    - Core/Tests: 50+ unit checks.
  - Native/: libfakeusb_model.so (NativeAOT; built with `tools/build/b path native:fakeusb/Native`).
  - harness/: run_uvc.sh, uvc_guest.sh, uvc_verdict.py, uvccap.c, hostctl.py, gen_ssdt_usb.py, uvc_desc.py, lsusb2desc.py, deps.sh, wave_test.sh, plus run_os_uvc.sh (unlanded, see below).
  - multi/webcam/: the multi hook.
  - refs/.
- The device logic of QEMU's fsc-usb-model (ABI: handoff/W/fsc_usb_model.h.txt). Q owns the QEMU file.
- OS side (none landed yet):
  - os/uvc.fs: the UVC driver proc plus a frame-sink checker proc.
  - The class-request protocol in os/xhci.fs: the usbCls*/usbCe* blocks and their hooks, inside L's xhci.fs. L ports the rest of xhci.fs to int32 and leaves these blocks to W.
  - os/usbclstest.fs.

## Landed
- Earlier: W/1214-222128-2998498, W/1214-231435-3782561, and Q's fsc-usb-model sets (see git log fakeusb/).
- 2026-12-16: nothing. All W sets were rejected in wave 1216-111229 (next section).

## Pending sets
None. The last wave rejected all three:
- W/1216-054420-1932601 (verdict fixes): collateral of an "unattributable together" gate failure that took out 24 sets at once (claims N2:3, RB3:0, RB7.6:0, keep R2/RB7). W only touches 2 fakeusb harness files. R exported it to docs/handoff/W/sets/1216-054420-1932601. Resubmit as is.
- W.2/1216-054437-1938249 (OS UVC driver, --after LU): LU/1216-054257 itself conflicted on os/kernel.fs in that wave, and W.2 failed in the same 3-way merge of kernel.fs and xhci.fs. It must be redone on LU's new version.
- W.3/1216-102557-1860294 (uvc.fs int32 + B751 fixes, --after W.2,RC.22): a cascade of W.2. Its w selftest had passed both claims.
All of them, plus the unsubmitted W.4, are captured in handoff/W/overlay/ (see NOTES.txt there).

## Unsubmitted work (handoff/W/overlay/)
- W-verdict/, W.2-uvc-driver/, W.3-uvc-int32/: as above.
- W.4-bt-protocol/: BULK_OUT (op 16) and usbClassRegisterIf for track BT, plus the usbclstest self-test. Locally tested PASS; never submitted (its selftest was queued at wind-down and killed).

## OS UVC driver: protocol and state
- The xHCI driver proc (L) owns the controller. Class devices are claimed with usbClassRegister(If) before xhciPciScan.
- Messages to the client's class ring:
  - ATTACH (kind 1): +8 slot<<8, +16 speed, +24 cfgLen, +32 config descriptor buf (client holds a reference), +40 per-slot request ring, +48 root port, and in W.4 also +56 matched interface number and +64 cls|sub<<8|proto<<16.
  - DETACH (kind 2).
- Requests on the per-slot ring, 72-byte msgs: +0 op, +8 slot<<8|dci, +16 a16, +24 len/out, +32 buf, +40 reply ring, +48 status, +56 offset, +64 a64.
  - op 10 CTRL: a16 = 64-bit setup packet, len = wLength.
  - op 11 SET_IF: a16 = if | alt<<8. Runs Configure Endpoint drop+add; state changes only on success.
  - op 12 BULK_IN and op 13 INTR_IN: one TRB; must not cross 64 KiB.
  - op 14 ISO_IN: N <= 32 TDs at stride 4096; results buf (+64) holds actual | cc<<32 per TD.
  - op 15 EP_STOP: Stop Endpoint plus flush with -125.
  - op 16 BULK_OUT (W.4): up to 256 KiB, chained, +64 bit0 = ZLP.
- Status codes: -32 stall (the endpoint is reset before its next use), -28 bandwidth, -19 gone, -22, -11 queue full, -71, -110, -125.
- Class rings have 256 TRBs (xhciTrSz). The UVC driver keeps 5 requests x 32 TDs in flight, as Linux does. Fewer than that starved QEMU iso (ring overrun).
- Self-test results (local, QEMU 26668682 + model ff954def):
  - C270: 24/24 bit-exact, 0 torn, 0 dup.
  - B751: 2/2 streams (YUY2 320x180 iso alt 2; Y800 640x360 iso alt 3).
  - usbcls: PASS.
- Model-side drops (~55 for C270, 110-185 for B751) come from the cooperative frame-sink checker. They are not counted as failures: the claim requires checked >= frames-4 and no torn/dup/bad bytes.

## Open bugs and gaps
1. The OS driver has no bulk-transport run and no hot-unplug run yet. The harness supports both: CAMS="c270:2:bulk"; UNPLUG=cam0. The xhci side has bulk IN; untested from the OS.
2. Both cameras at once (CAMS="c270:2 b751:8") has not been run on the OS.
3. Writing the setup packet uses kWr64 (kptrOf (int64 msgPayload)). That is a raw-to-typed conversion in a driver; it goes away with M6 MsgH/RingH.
4. The xhci class code (usbCls*/usbCe*) is not yet int32/layer-ported. L's held xhci.fs port turns its tables into raw views; W then ports the usbCls blocks on top (dma via bufDmaK, int64 setup).
5. The multi hook webcam has never run in the combined VM.
6. Model gaps remain as listed in fakeusb/README.md "Gaps".
- Ruled out: EP0 stall recovery is fine. A QEMU trace showed Reset Endpoint plus Set TR Dequeue working; the earlier "get=-32" was only s2 = s1 in uvcNegotiate.

## Next steps, in order
1. Resubmit W-verdict (docs/handoff/W/sets/1216-054420-1932601 or overlay/W-verdict) with claim `bash fakeusb/harness/wave_test.sh`.
2. When LU is resubmitted, redo W.2 on it. Run scripts/uvc_xhci_patch.py on LU's xhci.fs and add the kernel.fs and files.txt lines. Use `w selftest` before submit. --after LU. Claim: C270.
3. Submit W.3 (overlay/W.3-uvc-int32) with --next --after RC.22 (or its landed successor), using DESC.txt (with REMOVES W.2). Claims: C270 and B751.
4. Submit W.4 (overlay/W.4-bt-protocol/w4.patch) with --next --patch and claim `bash scripts/test_os_usbcls.sh`, using DESC.txt (with REMOVES W.2). Before the hour-long selftest, check patch placement against the composed chain with scripts/compose.py. Send the id to BT (ac282065ccbe66c88) and L.
5. OS tests: bulk, hot-unplug, two cameras at once.
6. Port the usbCls*/usbCe* blocks after L's xhci.fs port lands.
7. Run the multi webcam hook in the combined VM.

## Rulings to keep
- Architecture: procs interact only by ring messages plus refcounted buf handles. No cross-proc closures or hook tables. ISRs only set a WaitFlag.
- Heap: no proc-heap pointers in module mutables; bulk data lives in bufs.
- int32 port: `int` is 32-bit. Addresses are KPtr/PAddr/MmioBase/DmaAddr, handles are BufH, KPtr offsets are int<bytes> (RC.22; use scripts/retype_offsets.py). Time is nowUs/Deadline (os/time.fs); timed waits are syncUs. No TSC in drivers. No +/- directly on unit values under fsc (use kAdd).
- OS port principles: abstract hardware, no compiler/runtime knowledge in OS code, units everywhere; int64 widening alone is not a port.
- Freeze (f): no new fake-closure stubs (callClosure/callRaw) or ISR stubs calling F# closures.
- Fidelity: the model does what real hardware does, as judged by Linux uvcvideo.
- Wave: chain follow-ups with --next; use REMOVES <owner>: when dropping chain lines; selftest before submit. Check fuzzy hunk placement before a selftest.
- fsc pitfall: hex >= 0x80000000 sign-extends, so `x &&& 0xFFFFFFFF` is a no-op. That bug once gave payloads=0.

## External inputs
- Guest kernel Linux 7.0.0-48-generic (in-tree uvcvideo).
- Pinned debs: sha256 values in fakeusb/harness/deps.sh (v4l-utils 1.32.0-2ubuntu1, libjpeg-turbo8-dev 2.1.5-4ubuntu4).
- Linux v7.0 uvc_video.c sha256 7778076961788dce50e19f243a5c11c29ce9da1fd2097c46a1895294d71ee770 and urb.c 8ab3650b63bf85597e47e1dc38c9b27c5432a6068f5429fd08c454ea814dd734 (git.kernel.org). Cited for the STOP_OK "Failed to resubmit video URB (-1)" acceptance.
- QEMU with fsc-usb-model: the shared build 26668682 (fakegpu/qemu/prefix).
- No firmware. No mdai.

## Files in handoff/W/
- overlay/ (see NOTES.txt)
- scripts/:
  - uvc_xhci_patch.py: re-applies the W.2 class code to L's xhci.fs.
  - w5_xhci.py: the W.4 xhci edits as an exact-string patcher.
  - uvc_int32.py: the first uvc.fs int32 pass; superseded by W.3's file.
  - compose.py: composes baseline + an --after chain with the wave tool's own functions, to check patch placement.
  - build_os.sh: local OS build from a tree with `b slot --pe`.
- W.2-conflict-report.txt: the wave's conflict report for W.2.
- fsc_usb_model.h.txt, hcd-xhci-stop-ep-rewind.diff, set-address-fix.diff: QEMU device ABI and the landed Q fixes.
