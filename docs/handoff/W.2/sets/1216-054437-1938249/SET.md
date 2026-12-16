# Wave set W.2/1216-054437-1938249

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:conflict (applied after earlier sets): os/kernel.fs: 3-way merge conflict; os/xhci.fs: 3-way merge conflict  [/home/dave/Dev/fsc/.cache/wave/waves/1216-111229/conflicts/W.2]
- submitted: 2026-12-16 05:44:37
- base baseline: bb196637c4a278ac
- --after: LU W
- files: 5 changed

## Description

W.2 (track W, after LU and W): OS USB Video Class driver through L's xHCI driver proc, with message passing only. xhci.fs gains class-device plumbing (usbClassRegister cls ring). Devices with a claimed interface class are configured, and their owner gets an ATTACH msg (slot, speed, config-descriptor buf ref, per-slot request ring, port) and later a DETACH. The per-slot request ring takes 72-byte requests: CTRL 10, SET_IF 11 (Configure Endpoint drop+add of the interface's endpoints; state changes only on success), BULK_IN 12, INTR_IN 13, ISO_IN 14 (N<=32 isoch TDs at stride 4096; the results buf holds actual|cc<<32 per TD), EP_STOP 15 (Stop Endpoint + flush). Completions come back on the client's reply ring with status (-32 stall, -28 bandwidth, -19 gone, -22, -11, -71, -110, -125). Class rings have 256 TRBs (xhciTrSz per ring). New os/uvc.fs: the UVC proc parses VC/VS descriptors (the first uncompressed format, the smallest frame, iso alts and ESIT, bulk ep, bcdUVC). Per streaming interface it runs PROBE SET/GET, then COMMIT (probe length 26/34/48 by bcdUVC), SET_IF to the smallest alt that fits dwMaxPayloadTransferSize, and keeps 5 requests x 32 TDs in flight (as Linux uvcvideo). Payloads are reassembled by FID/EOF/ERR into M bufs and posted as frame msgs to a sink proc. The sink checks each frame bit-exactly against the fakeusb test pattern (counter bands, all pixels) and reports dup/drop/torn. Result: "[UVC] TEST PASS slot= streams= cameras=". kernel.fs: uvcRegister before xhciPciScan and uvcStart after usbStackStart; files.txt: uvc.fs after xhci.fs. Claim fakeusb/harness/run_os_uvc.sh boots the OS with an emulated Logitech C270 (fsc-usb-model on qemu-xhci) and needs the OS TEST PASS, no panic and the model-side verdict PASS. Local result on the pre-rebase tree: 24 frames checked, torn 0, dup 0, badbytes 0, PASS. Not new OS-core work; an int32-port follow-up (--after RC.3) comes next.

## Claims (tests)

    CAMS="c270:2" bash fakeusb/harness/run_os_uvc.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
