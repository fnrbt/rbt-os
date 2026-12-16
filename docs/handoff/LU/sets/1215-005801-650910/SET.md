# Wave set LU/1215-005801-650910

- status: NOT QUEUED; last wave result: DEFERRED in wave 1215-014613:stays queued for the next wave: depends on rejected L (its own claimed test(s) fail: claim:LU:0)
- submitted: 2026-12-15 00:58:01
- base baseline: 12f430a06aa7a02e
- --after: T L
- files: 5 changed

## Description

LU: USB HID keyboard+mouse through T's input rings (after T + L). xhci.fs: HID interrupt-IN kept queued; usb ISR wakes via isrWake; boot-report parse -> inputPost (keyboard dev kind 4: KEY usage/pressed + SYN; mouse dev kind 3: REL x/y/wheel + BTN + SYN). inputSrcProc services the USB HID ring (sync Recv, 10 ms timeout) + PS/2; console conProc blocks on inputRead from its subscribed ring (KEY|REL|BTN); 'keys' trace echoes [KBD]/[PTR]. base.fs keyboard queue removed (T removed the pointer queue). kernel.fs: conInputRing subscribe before console spawn, inputSrcPid spawn; keeps T's tpdStart/ecStart hooks. Claim: scripts/test_os_usb_input.sh (qemu-xhci + usb-kbd + usb-mouse via monitor sendkey/mouse_move/mouse_button; asserts console help, [PTR] rel 10/5, btn 1/0).

## Claims (tests)

    bash scripts/test_os_usb_input.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
