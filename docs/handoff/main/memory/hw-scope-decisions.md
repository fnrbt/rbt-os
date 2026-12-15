---
name: hw-scope-decisions
description: User decisions on which real hardware features to emulate/support (in scope vs deferred)
metadata:
  node_type: memory
  type: project
  originSessionId: 41392710-c308-4c7b-8992-b85d953b8361
  modified: 2026-12-15T05:24:25.391Z
---

Hardware scope decisions for the emulated-PC + OS work (decided by the user):
- 2026-12-14: Intel IPU6 / MIPI built-in cameras are OUT for now. The user's own laptop is not a premium model; its built-in camera is USB (UVC). USB webcams (external + built-in on an internal port, with IR interface) are IN (track W).
- 2026-12-14: HDCP 2.2 (needs an emulated MEI/CSME device) is held, pending the user's decision; HDCP 1.4 is in.
- Test machine not chosen yet ("jsut keep going").
- Default stance: "we need all that stuff". Model what real laptops/PCs of the ADL era have, judged by Linux.

**Why:** the user is targeting ordinary laptops/PCs, not premium ultrabook-only features.
**How to apply:** don't start IPU6 or other premium-only blocks without asking; when the test laptop is chosen, recheck this list against its real hardware.
