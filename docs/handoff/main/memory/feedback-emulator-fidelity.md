---
name: feedback-emulator-fidelity
description: "Emulated GPU must match real hardware (judged by Linux driver acceptance), not parity with an earlier implementation"
metadata:
  node_type: memory
  type: feedback
  originSessionId: 41392710-c308-4c7b-8992-b85d953b8361
  modified: 2026-12-14T23:28:05.915Z
---

For the fake Intel GPU (fakegpu/, F# on libvfio-user, replacing scripts/fake_gpu_vfio_user.py), the user said (2026-12-14): don't care what the F# or Python versions do; do what real hardware does, as judged by Linux i915 accepting the device cleanly. Timing-window issues: work within them or patch Linux.

**Why:** the emulator exists to stand in for hardware when developing the fsc OS Intel driver; matching an earlier model's quirks is meaningless.
**How to apply:** use Linux i915 source/headers, Intel PRMs and fakegpu/regs/intel_regs.fs as truth; use strict Linux dmesg verdict (no WARN/flip_done timeouts/state mismatch) as acceptance; treat old-model quirks as bugs. Also: never use /tmp for anything (user instruction same day). See [[fsc-build-quirks-2026-12]].
