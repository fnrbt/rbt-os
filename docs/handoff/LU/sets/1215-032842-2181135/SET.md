# Wave set LU/1215-032842-2181135

- status: PENDING (queued); never gated
- submitted: 2026-12-15 03:28:42
- base baseline: 6b58ddfab54042f9
- --after: L
- files: 5 changed

## Description

LU: USB HID keyboard+mouse through T's input rings (after T + L). xhci.fs: HID interrupt-IN kept queued; usb ISR wakes via isrWake; boot-report parse -> inputPost (keyboard dev kind 4: KEY usage/pressed + SYN; mouse dev kind 3: REL x/y/wheel + BTN + SYN). inputSrcProc services the USB HID ring (sync Recv, 10 ms timeout) + PS/2; console conProc blocks on inputRead from its subscribed ring (KEY|REL|BTN); 'keys' trace echoes [KBD]/[PTR]. base.fs keyboard queue removed (T removed the pointer queue). kernel.fs: conInputRing subscribe before console spawn, inputSrcPid spawn; keeps T's tpdStart/ecStart hooks. Claim: scripts/test_os_usb_input.sh (qemu-xhci + usb-kbd + usb-mouse via monitor sendkey/mouse_move/mouse_button; asserts console help, [PTR] rel 10/5, btn 1/0). Resubmitted on bb5b678 with L's wave-7 kernel.fs fix (no unlocked checkTimers). Also fixes a merge duplicate: tpdStart ()/ecStart () ran twice (T's hooks landed in the baseline and the old LU copy re-added them; two EC procs + two touchpad probes). Suspected cause of the smp4 soak stall (minus-LU passed claim:L:3).

## Claims (tests)

    bash scripts/test_os_usb_input.sh

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
