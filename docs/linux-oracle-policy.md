# Linux Oracle & Fake-Device Testing Policy

Rules for when a driver stack's Linux-oracle / fake-device model is **exhausted**, what tests are allowed, and where driver effort should go next.

## What Fake-Device Models Prove (and What They Don't)

Software device models (`fakewifi`, `fakeamd`, `fakegpu`, `fakeusb`) and QEMU virtual hardware (NVMe, AHCI, xHCI, HDA, `virtio-*`) are built to:

1. Validate **register/command/queue/DMA protocols** against real Linux driver behavior (NativeAOT Linux oracle or recorded register/command traces).
2. Catch **bring-up crashes, framing bugs, state-machine deadlocks, and fault/reset recovery bugs** deterministically without physical hardware.
3. Prevent **regressions** in CI/KVM after kernel or driver refactors.

They **cannot** prove:

- Physical link training, PHY/SERDES calibration, panel eDP/DP timing, or analog audio quirks.
- Real silicon errata, firmware loader timing, RF/regulatory behavior (e.g. AX210/MT7922), or power-state wake races.
- Hardware DMA coherency, PCIe AER/LTR/ASPM edge cases, or real interrupt coalescing/MSI-X pacing.

## Oracle-Exhaustion Stop Criteria

Assess each **generation and capability** separately. For example, a working Kaby Lake display flip does not establish that Iris shaders execute or that a compositor respects a shared buffer's lifetime. A track is **Oracle-Exhausted** — and wave iteration MUST STOP — when **all** of the following hold:

1. **End-to-end KVM suite passes** against the modeled device (bring-up, primary I/O or scanout/connect path, and teardown).
2. **Reset, error, and fault-recovery paths** defined by the model pass (e.g. command failure, FW reload/quarantine, link/power reset, hang recovery).
3. **No new modeled hardware behavior remains** — the last wave only added defensive bounds checks, redundant state guards, or duplicate assertions against synthetic inputs that the model already handles.

Once a track is Oracle-Exhausted, it enters **maintenance-only** mode: run its existing regression suite when relevant code changes, do NOT launch open-ended "hardening waves" against the same fake device.

## Banned Test Patterns

- **NO source-text-scanning ("source-sync") tests:** tests MUST NOT use `File.ReadAllText` + `src.Contains(...)` (or regex/slicing) to assert that specific source lines appear in `os/*.fs`. Those checks break on harmless refactors, verify nothing about runtime behavior, and inflate test counts artificially.
- **Exception:** checking generated/shared **binary ABI headers** for layout parity is acceptable only when paired with runtime execution tests exercising the actual ABI boundary.
- **NO defensive micro-guard churn:** do not invent synthetic "wave" commits adding speculative null/bounds checks without a failing model/runtime test, oracle discrepancy, or real-hardware trace demonstrating the bug.

## Valid Next Steps After Oracle Exhaustion

When a stack hits exhaustion, put engineering slots into:

1. **Real hardware bring-up & traces** (physical Intel/AMD GPUs, real Wi-Fi NICs, ThinkPad/laptop platform I/O).
2. **Genuinely new device classes or protocol features** not yet modeled or driven (e.g., Bluetooth USB, UVC cameras, SDHCI, 802.11ax/Wi-Fi 6, Navi 22 native path).
3. **Real user-facing OS & runtime work** (capability-scoped POSIX libc, `HvWayland` multi-toolkit compatibility, Podman/Flatpak Linux service VM UX).

## Current Driver Oracle Status

| Subsystem | Model / Harness | Status | Next Valid Trigger |
| --- | --- | --- | --- |
| **AMD GPU** | `fakeamd` (QEMU + `libfakeamd.so`) | **Oracle-Exhausted** (maintenance-only) | Physical GPU bring-up or new GPU family / display feature |
| **Intel display** | `fakegpu` (modeled display/pipe/panel paths) | **Oracle-Exhausted** (maintenance-only) | Physical Intel GPU bring-up or new generation/display feature |
| **Kaby Lake graphics** | `models/gpu/harness/gen9_oracle.sh` | Differential coverage of Iris GLES scenes, native triangle, shared surface composition | New pipeline state, independent workload discrepancy or hardware evidence |
| **Platform IO** | QEMU NVMe/AHCI/xHCI/HDA + `fakeusb` | **Oracle-Exhausted** (maintenance-only) | Physical hardware bring-up or new controller class (e.g. SDHCI, BT, UVC) |
| **Wi-Fi** | `fakewifi` (IWL/MT7922 models + WPA2/WPA3) | **Oracle-Exhausted** (maintenance-only) | Real AX210/MT7922 hardware bring-up or 802.11ax feature work |
