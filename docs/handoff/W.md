# Track W: USB Video Class webcam (fakeusb)

## Owned
- fakeusb/: the whole tree.
  - Core/: an F# UVC camera model with two profiles:
    - Logitech C270, external and hotpluggable;
    - Chicony B751-style built-in laptop camera (RGB + IR, privacy switch).
    - Stream.fs handles iso + bulk with payload headers (FID/EOF/PTS/SCR) and MJPEG/YUYV/GREY plus a test pattern.
    - Core/Tests has 50+ unit checks.
  - Native/: libfakeusb_model.so, NativeAOT.
  - harness/: run_uvc.sh, uvc_guest.sh, uvc_verdict.py, uvccap.c, hostctl.py, gen_ssdt_usb.py (ACPI _UPC/_PLD), uvc_desc.py, lsusb2desc.py, deps.sh, wave_test.sh.
  - multi/webcam/: the multi hook.
  - refs/.
- The device logic of the fsc-usb-model QEMU device (ABI: fsc_usb_model.h, copy in W/). Q owns the QEMU file and the patch.

## Landed
- W/1214-222128-2998498 (wave 1214-224130)
- Q/1214-223713-3151599: the fsc-usb-model device plus the qemu-xhci Stop-EP dequeue rewind
- Q/1214-231423-3780961: the fsc-usb-model SET_ADDRESS snoop fix
- W/1214-231435-3782561 (wave 1214-233440): bulk byte-stream fix, polling harness, README
- Pending sets: none. Unsubmitted work: none (W/overlay/NOTES.txt).

## Verified (private QEMU carrying the same fixes as the landed Q sets; Linux 7.0.0-48-generic, uvcvideo)
| Run | Result |
|---|---|
| c270 xHCI iso | v4l2-compliance 58/58; 8/8 pattern captures; controls; unplug; suspend; audio; removable/hotplug ACPI. All PASS. |
| b751 xHCI iso | 57/58; 7/7 captures incl. IR GREY; privacy 0->1->0 gives dark frames; fixed/hardwired ACPI. All PASS. |
| c270 EHCI | All PASS |
| c270 bulk, b751 bulk | All PASS |

The 1 failure on b751 is accepted. uvcvideo exposes the UVC 1.5 ROI controls at V4L2_CID_USER_UVC_BASE+1/+2 (uvcvideo.h:43-44) through its own QUERYCTRL (uvc_ctrl.c uvc_query_v4l2_ctrl), not through v4l2-ctrls. v4l2-compliance 1.32 v4l2-test-controls.cpp:325 then fails "expected N private controls, got 0". Real cameras with ROI hit the same failure. uvc_verdict.py encodes the acceptance and the citation.

## Open items
1. The multi hook "webcam" has NEVER run in the combined VM. Until the shared fakegpu/qemu prefix is rebuilt with the Q sets, `wave_test.sh` and the hook SKIP: they test for fsc-usb-model in QEMU.
2. The OS-side UVC driver is not started. L accepted this contract for the xHCI owner proc:
   - CTRL op 10; a STALL returns cc -32;
   - SET_INTERFACE runs Configure Endpoint first; a bandwidth error returns cc -28;
   - iso/bulk/intr requests carry buf handles, with per-packet results in a second buf;
   - DETACH completes outstanding requests with cc -19.
   L will ping W (or a successor) to draft ops 11/14/15/16 (iso TRBs, endpoint context) against L's overlay after L's scheduler set lands.
   - The driver must follow the architecture rule: messages on rings plus buf handles only, no cross-proc closures.
   - Use M's bufs.
3. QEMU record/replay with the usb model is untested.
4. Model gaps are listed in fakeusb/README.md under "Gaps":
   - MS OS 2.0 descriptor stalls; MSXU metadata off;
   - DFU detach no-op;
   - image controls do not alter pixels;
   - high-speed only (no full-speed descriptors for UHCI/OHCI);
   - B751 control ranges are estimated.

## Next steps, in order
1. After the shared QEMU prefix is rebuilt (Q/Z), run `bash fakeusb/harness/wave_test.sh`. It must run the oracle legs (c270 iso, b751 iso incl. IR, c270 bulk) and not skip them.
2. Run multi hook webcam in the combined VM (built-in b751 + external c270), and fix whatever the hook reveals.
3. Write the OS UVC driver on top of L's xHCI owner: ctrl/probe-commit, alt-setting selection, iso first and then bulk, payload header parse, and frames into M's bufs. Test it against this model on both cameras.
4. Close the README gaps, starting with full-speed descriptors and image controls that change the pixels.

## External inputs
- Guest kernel: Linux 7.0.0-48-generic (fakegpu/runs/.kernel), in-tree uvcvideo.
- Pinned debs (sha256 values in fakeusb/harness/deps.sh):
  - v4l-utils 1.32.0-2ubuntu1 and its libs;
  - libjpeg-turbo8-dev 2.1.5-4ubuntu4.
- QEMU 11.1.4 plus the fsc core (Q).
- Reference descriptor sources: fakeusb/refs/ (public lsusb dumps; provenance in refs/SOURCES.txt).
- No mdai usage. No firmware.

## Files in handoff/W/
- fsc_usb_model.h.txt: ABI 1 header.
- hcd-xhci-stop-ep-rewind.diff, set-address-fix.diff: the QEMU fixes, for reference (both landed via Q).
- overlay/NOTES.txt
