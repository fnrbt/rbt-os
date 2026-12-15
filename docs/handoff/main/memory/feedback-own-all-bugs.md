---
name: feedback-own-all-bugs
description: "Fix OS/compiler bugs found along the way instead of handing them back to the user as \"your code\""
metadata:
  node_type: memory
  type: feedback
  originSessionId: 41392710-c308-4c7b-8992-b85d953b8361
  modified: 2026-12-15T00:14:17.617Z
---

When working toward a goal (2026-12-14: "a working OS that draws to Intel graphics"), the user expects me to fix any OS or compiler bugs that surface, not report them as the user's to fix, and to keep working without stopping for check-ins.

**Why:** user pushed back on "bugs in your code you should look at" — all of os/ and the compiler are in scope.
**How to apply:** treat discovered bugs in os/*.fs or the fsc compiler as part of the task; assign/fix them, back up files first (repo has uncommitted user work), and keep going. See [[fakegpu-intel-emulator]].
