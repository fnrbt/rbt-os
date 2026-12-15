---
name: os-deprivileged-procs-design
description: "Design for ring-3 untrusted \"deprivileged\" processes in the fsc OS — capability/ring-IPC primary, single yield SYSCALL, virtual memory via paging"
metadata: 
  node_type: memory
  type: project
  originSessionId: 23f5f174-292d-4cbb-9795-687c8cff0918
---

# Two-tier process model

- **Native (trusted) procs**: ring-0, identity-mapped, share address space with kernel. `yield_` is a function call. No MMU isolation — trusting the fsc compiler (no `unsafe` escape hatches). Coroutine-cheap context switch (~tens of cycles).
- **Deprivileged procs**: ring-3, own page table (U/S bits, PCID worth wiring early). Isolated by MMU from kernel and from each other. Pay TLB cost on CR3 switch (mitigated by PCID) and SYSCALL cost on entry (~50–100 cycles).

# IPC: rings-primary, SYSCALL-minimal

- **Primary IPC is shared-memory ring buffers (capabilities).** User-to-user, user-to-service, user-to-kernel-service — all rings. No kernel in the data path of cross-service calls. This is what makes hierarchical services cheap (`A → B → C` is N enqueues, not N*2 transitions).
- **Deprivileged procs see exactly one SYSCALL**: `yield-until-any-of-these-caps-is-ready` (option (b) from discussion). They can't HLT/MWAIT themselves; this is the kernel-as-scheduler capability every program implicitly holds.
- **SYSCALL becomes the privileged primitive only the trust core uses** to set up rings, page tables, spawn procs, etc. Normal programs never issue one on the data path. This makes every "syscall" (mmap, open, write) interceptable/decoratable transparently — sandboxing/tracing/replication is just inserting a proc between the cap holder and the real service.
- **Rings need bounds-checking on the receive side** since contents come from untrusted code. Prefer inline payloads or offsets-into-shared-buffer; never raw pointers.

# Per-process namespaces (no global FS)

- No canonical `/`. Each program assembles its own filesystem world from caps it was handed at spawn.
- "Mount" = "I received a cap and chose to expose it under name X in my local namespace." Not a privileged kernel op.
- A program can re-export pieces of its namespace as new caps to its children (sandbox/chroot-equivalents fall out for free).
- **Path resolution is a per-process library**, not a kernel/VFS service. Program holds a tree of `(name → cap)` bindings in its own memory; only when it hits a cap-binding does a ring message go out.
- **Storage cap flavors**: raw-block, filesystem-root, single-file, db handle. VFS understands a few natively; rest are opaque ring endpoints the program treats as services.
- The existing [[vfs.fs]] is partially there but the cap registry is currently global; eventually wants splitting into (a) JFS-cap-issuer service and (b) per-program namespace library.

# Wait strategy abstraction

- Single `WaitStrategy` DU with two knobs: spin budget (cycles before sleep), sleep mechanism (HLT+interrupt, MWAIT-on-cacheline, never). Plumbed through every "no work right now" site: scheduler idle, empty ring, IPC recv.
- **Server build**: infinite spin, no interrupts armed, IDT mostly empty.
- **Responsive build**: short spin → MWAIT (preferred, wakes on cache-line write, no interrupt needed) → HLT+timer fallback.
- **For depriv procs**: spin or yield-via-SYSCALL only; HLT/MWAIT are privileged.
- **For VM guests (future)**: HLT+doorbell-VMCALL on empty→non-empty ring transitions; steady state still pays nothing.
- Currently a runtime DU since fsc doesn't optimize yet; written as if it'll be inlined later. Branch+indirect per wait site is acceptable for now.

# Interrupts: hybrid (poll-first)

- Poll virtio queues, xHCI event ring, UART in scheduler loop.
- Keep timer interrupt + IPIs only as wake-from-HLT mechanism.
- ISRs stay minimal — set a flag, return. No allocation, no schedLock, no work.

# Loader path for depriv procs

- Loader is a native proc holding a VFS cap. Reads ELF via ring → VFS → JFS, sets up page table with U/S, IRETs into ring-3 entry point at CPL=3.
- Initial cap set handed at spawn (probably an array at a fixed VA, like Linux auxv).
- FAT32 only used at boot to get the EFI binary + initial files onto JFS. Application layer never touches FAT32.

# Medium-term: .NET on top

- .NET CLR will run as the first "VM-style" process, with a C shim as platform adapter to OS rings/caps.
- DLLs live in a filesystem (JFS), reached via VFS cap.
- This is what justifies the C-loader work — C shim is the bridge between unmanaged depriv procs and the CLR.

# Future: hypervisor (separate, later)

- True VMX/SVM guests are a separate tier, not the current "depriv proc" work. See [[os-architecture]] note about [[vmx.fs]] state.
- For VMX guests, same ring pattern applies; only edge case (HLT, fault, doorbell-on-edge) takes a VMEXIT.
