---
name: goal-os-under-qemu
description: Standing goal (2026-12-14) — the OS must run as a usable desktop on stock QEMU (graphics, keyboard, mouse); don't let it slip behind emulated-HW work
metadata:
  type: project
---
User, 2026-12-14: "also don't forget making the os run under qemu" (after asking if the OS runs in QEMU with graphics, keyboard and mouse).

State then: virtio-gpu 2D worked; USB keyboard and mouse were dead (HID endpoints never polled); no cursor.

**Why:** a stock-QEMU desktop is the everyday dev/demo target, separate from the emulated Intel hardware work.

**How to apply:** keep it as an explicit milestone with an owner and a gate test:
- os/run-desktop.sh;
- virtio-gpu plus a GOP/std-VGA fallback (see [[feedback-two-devices]]);
- USB and PS/2 keyboard, mouse with cursor;
- an os-virtio-desktop test in check_all.

Related, same day: the user approved a hypervisor track (H): Linux guests in our OS. The idea for later is a "live driver oracle": pass a real device through to a Linux guest on real HW and trap/log its MMIO, to check the models against real silicon.
