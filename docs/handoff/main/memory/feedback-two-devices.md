---
name: feedback-two-devices
description: For every device class, build/support two different devices from the start so OS driver APIs don't bake in one device's assumptions
metadata:
  type: feedback
---
User (2026-12-14): "for all device types we should start with two devices so nothing gets accidentally designed in an unportable way, like the assumption that we only had igpu".

**Why:** J3's GPU buffer design initially assumed an integrated GPU (no VRAM, physical addresses, LLC coherency); a second device would have exposed it.

**How to apply:** each device class gets two dissimilar devices (emulated model + OS driver), and the OS-side class API is designed against both. Pairs chosen: GPU Intel ADL iGPU + Intel DG2 dGPU (virtio-gpu also exists); NIC I226 + Realtek RTL8125; Wi-Fi Intel AX211 + MediaTek MT7922; storage NVMe + AHCI; audio HDA HDMI + analog codec; webcams external + built-in UVC. See [[hw-scope-decisions]].
