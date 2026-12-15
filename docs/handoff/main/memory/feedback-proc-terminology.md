---
name: feedback-proc-terminology
description: Two proc kinds named on the structural (isolation) axis — "native procs" (ring-0) vs "isolated procs" (ring-3); never use functional names like "driver" or "user"
metadata:
  node_type: feedback
  originSessionId: fccd300b-b63d-4aa3-92de-e6ad6a3693bc
---

Two kinds of processes in the fsc OS, **named on the structural axis (isolation), never on what they do**:

- **Native procs** — ring-0, identity-mapped, share address space with kernel; each has its own GC heap and IPC ring buffers. Defined in `os/proc.fs`. Term comes from the [[os-deprivileged-procs-design]] doc.
- **Isolated procs** — ring-3, MMU-isolated, own PML4 (kernel half shared by reference, user half private). Wired up in `os/usermode.fs`. ELF/C programs run as these.

**Why:** the user pushed back hard (twice) on functional names. "User procs" is wrong because *both* kinds are user-level. "Driver procs" is wrong because a native proc that's e.g. a database server or a web server is not a driver — driver describes what it does, not what it is. The distinguishing feature is **isolation** (MMU + ring 3) vs **sharing** (ring 0, shared AS). Pick names that describe that axis only.

**How to apply:** name new code along the structural axis. `nativeProc*`, `isolatedProc*`, `iproc*`. Don't say "the driver process" when you mean "a native proc that happens to drive virtio-blk" — say "the virtio-blk proc" or "the native proc that fronts virtio-blk." Existing names like `gpuProc`, `vfsProc`, `os/usermode.fs`, `um*` are fine; they're either functional (gpuProc) or predate the convention.
