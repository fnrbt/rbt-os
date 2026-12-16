# Coordinator handoff (main)

The project was run by one coordinator ("main") with about 33 parallel track agents (roster: agents.txt).
They integrated through synchronized waves: tools/wave/w gates every submitted set, attributes failures, lands passing sets and commits each wave.
Builds and VMs were shared through tools/build/b.
memory/ holds the coordinator's long-term notes; MEMORY.md is the index.

## User's standing instructions (verbatim where quoted)
- Fidelity: "we should do what the real hardware does, as judged by linux driver acceptance"; "work within it or patch linux". The emulated devices must act like the real hardware, as judged by Linux drivers in strict mode.
- Never use /tmp. Never test GUI on the user's live display; use headless or private Xvfb.
- "you're going to fix any os bugs that pop up too. and keep working." Own every bug found along the way.
- OS model: separate processes with small GC heaps. "big data in gc heap is definitely wrong". Bulk data goes in out-of-heap refcounted bufs passed through rings. Drivers are pipelines of small-heap procs.
- Processes interact ONLY by message passing: "callbacks between processes?!! that's not allowed"; "sending addresses across processes makes no sense!!". Typed [<Struct>] [<Message(kind)>] messages; see docs/globals-design.md.
- Every device class gets two dissimilar devices, so APIs stay portable.
- Scheduler: hybrid. Native ring-0 procs are cooperative; isolated ring-3 procs are preempted. Multi-process ring 3 is approved.
- Work in synchronized waves; commit each wave (user approved).
- Scope:
  - IPU6 cameras OUT; HDCP 2.2 HELD; USB webcams IN.
  - Wi-Fi: OS drivers for both chips, approved this session.
  - Bluetooth: in parallel, approved this session.
  - dGPU (Arc DG2) readiness.
  - 3D plus an accelerated compositor.
  - Hypervisor with Linux guests, plus a Linux Wayland desktop shown in a window in our OS (no guest 3D).
  - Compositor recording with Intel VDEnc H.264; the CPU encoder only as fallback, reference and second device.
  - Standing milestone: a usable desktop on stock QEMU.
- Hosts:
  - mdai (the physical host) may be borrowed for KVM tests, but leave nothing on it when inactive.
  - Its AX200 may be rebound at runtime only and must be restored.
  - Never touch its GPUs or X550 NICs. Never associate with real networks.
- Nothing is filed upstream (QEMU bugs etc.) without the user's approval. 3 QEMU bug drafts exist, unposted; see handoff/Q.
- Git: no pushes or history rewriting without asking. Commits end with a Co-Authored-By trailer.

## State at wind-down (2026-12-15 ~03:40)
- Wave 7 landed (commit 59ed052). Wave 8 never ran: the daemon was held for the compiler/ move verification (Z).
- Every pending set is exported to branches wip/<TRACK>/<set-id> (by R). Unsubmitted work is under docs/handoff/<TRACK>/overlay/.
- Top blocker: L's scheduler quantum/wake-latency fix, rejected in wave 7 on claims L:2 and L:3. N2, J, J2, H and A depend on it.
- Open bug: G3's ADL-S waitboost spinner hang. It's a nondeterministic race in the model, exposed by host timing; an rr capture was in progress.
- Per-track status, pending sets and next steps: docs/handoff/<TRACK>.md.

## Caution for whoever resumes
- The pending sets have never been composed and tested together. WF tried a shared tree plus several queued sets, and it failed to typecheck: N2's set 5 netdev.fs uses names that composition doesn't define, and kernel.fs still calls mprocHook, which M2 removes. Land the sets one wave at a time in the README order, and rebase each unsubmitted overlay onto whatever actually landed.
- Master at the wave-7 baseline has NO storage stack: J3b's stale overlay deleted it. V3 restores it, so land it early.
- Many "unsubmitted" overlays were never compiled; each one's NOTES.txt says so. Treat them as drafts.
