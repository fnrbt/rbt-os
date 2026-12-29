# Trusted Code, Capability Tables, and Format-Blind Loading

Design note covering how `rbt-os` separates ring-0 **managed processes** from ring-3 **user processes**, gates ring-0 execution with unforgeable kernel capability tags (without code signing or PKI), re-mints trusted code handles across reboots, and shares verified allocation-free `.rbo` library routines across the heap boundary.

## 1. Two Coequal Process Models

- **Managed processes (ring 0):** code emitted by `rbt-compiler` with language-level isolation (no raw memory/MMIO primitives, enforced GC safepoints, independent per-process moving GC heap). Communicates strictly through kernel IPC and `CapRpc`, holding zero ambient authority.
- **User processes (ring 3):** hardware-isolated `UserProcess` instances ([`os/user_process.fs`](../os/user_process.fs)) with separate `CR3` address spaces, strict W^X segments (`CodeRx`, `DualCodeWx`, `PrivateRwNx`, `LazyRwNx`), hierarchical `Domain` budgets, revocable `AdoptCap` reparenting, and atomic `handover`. Used for native C/musl, `.NET`, NT/Win32, and untrusted JIT output (such as the browser document VM).

## 2. Kernel Capability Tables & Brand Bits (`os/ipc.fs`, `os/cap_rpc.fs`)

Ring-0 execution is gated by unforgeable kernel capabilities rather than file paths, hashes on the wire, or code signatures:

- Buffer table entries track `{ Gen, Refs, Len, Holders }` plus **kernel-private brand bits** that never appear in IPC wire handles:
  - `bufFrozenBit = 0x80000` — immutable data (`FrozenBuf`)
  - `bufExecutableBit = 0x100000` — sealed callable module (`BoxImage`)
  - `bufTrustedRboBit = 0x200000` — compiler-trusted `.rbo` code (`TrustedRbo`)
- Wire handles carry only `(slot index, generation)`. Generic `bufCheckFrozen` masks out brand bits, while `rboReceive`, `rboReadBytes`, and `boxReceive` explicitly check the per-process holder table (`bufHFind e me bufHeldKey`) and the required brand bit.
- A plain `FrozenBuf` or `BoxImage` grant can never be relabeled as `TrustedRbo`.
- `CapRpc` transfers `TrustedCode of TrustedRbo` (`trustedCodeKind = 9`) with kernel-managed reference counting and automatic release on channel close or error.

## 3. Boot-Once `RboMinter` & Closing Open Recursion (`os/ipc.fs`, `os/kernel.fs`, `user/packages/packages.fs`)

- `rboMintAuthority ()` yields `Some RboMinter` **exactly once** during boot (`rboMinterClaimed`); any subsequent call returns `None` (and kernel boot panics if already claimed).
- Only a holder of `RboMinter` can call `rboSealTrusted`, `rboMintFromBytes`, or `Packages.requireTrustedRboHandle` to seal private bytes into a `TrustedRbo`.
- **No open-recursion privilege escalation:** downstream processes may freely wrap, filter, extend, or replace `Packages/1` providers or dynamic loaders for their children. Because ring-0 loaders (`ManagedLink`, `PkgAppHost`) accept only a `TrustedRbo`—never raw bytes or a `FrozenBuf`—no descendant can declare arbitrary bytes safe for ring 0.
- **TCB boundary:** `rbt-compiler` and any process granted `RboMinter` sit inside the ring-0 TCB; everything else is isolated in ring 3.

## 4. Private Storage & Re-Minting Safe Code on Boot (`user/packages/packages.fs`, `services/storage/block_lease.fs`)

Everything in `rbt-os` is private unless explicitly shared: a process's `BlockLease` or `VfsScope` is inaccessible to parents, siblings, or children that were not granted it.

- The root `Packages/1` store owns a private durable `BlockLease` volume containing:
  - A double-buffered, IEEE CRC-32-checked index storing each package's canonical SHA-256 digest and `Provenance` (`TrustedManagedRbo` vs. `UntrustedArtifact`).
  - Immutable content-addressed asset blobs verified against SHA-256 on read (`Err CorruptStore` on any bit flip).
- On reboot, the root authority mounts the private store (`Packages.mountStore`), retains `RboMinter` exclusively behind `Packages.requireTrustedRboHandle`, and re-mints `TrustedRbo` handles only for packages recorded with `TrustedManagedRbo` provenance. `UntrustedArtifact` packages remain confined to ring-3 `UserProcess` instances.
- Because no untrusted process holds write authority to the store's `BlockLease` or `PackageStoreAdmin/1`, provenance persists across reboots without cryptographic keys or certificate chains.

## 5. Capability-Based Dynamic Loading & `NoAllocSysV` (`os/rbo.fs`, `os/managed_link.fs`)

- **Format-blind kernel:** the kernel core has no built-in knowledge of ELF, PE, `.rbo`, Python wheels, or `.NET` assemblies. Format parsers live in ordinary libraries; a loader capability pairs a parser with mapping/execution authority (`UserProcess` for ring 3, or `TrustedRbo` + `ManagedLink` for ring 0) and resolves dependencies strictly through a supplied `Packages/1` grant (zero ambient paths or global search order).
- **Relocation tables, no global GOT:** `rbt-compiler` `.rbo` loading links via explicit relocation/patching tables (`ManagedLink` / `os/rbo.fs`).
- **Cross-heap boundary & `NoAllocSysV` (`RBTAOTM1` v3):** ordinary `.rbo` functions assume the `rbt-compiler` GC heap layout (shared by ring-0 managed processes and the unified-heap browser, unsafe for foreign ring-3 heaps). Functions verified by `rbt-compiler` as allocation-free carry `symbolFlagNoAllocSysV = 0x02` (or `symbolFlagNoAllocSysVHelper = 0x04`). `Rbo.linkForeignNoAllocSysV` extracts strictly the verified allocation-free transitive closure (e.g. `Rbt.Stdlib.rbo` math routines) so ring-3 user processes call pure library code directly without syscall trampolines.
