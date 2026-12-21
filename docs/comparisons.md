# Architecture Comparisons

A grounded comparison of `rbt-os` against five systems that share parts of its design space: compiler-isolated managed OSes, capability microkernels, recursive desktop frameworks, and memory-safe POSIX-like kernels.

`rbt-os` is an experimental, pure-F# hybrid capability OS: language-secured `.rbo` packages attested by `rbt-compiler` can run natively in ring-0 with explicit capabilities and moving GC heaps, while untrusted or foreign artifacts (`.NET`, `rbt-media`, browser `BLV4SNAP` Document VM, C workers) run in hardware-isolated ring-3 `UmSandbox` domains with strict W^X and zero Linux/POSIX syscall emulation.

---

## Side-by-Side Comparison

| Dimension | `rbt-os` | Midori / Singularity | Fuchsia (`Zircon`) | Genode (`Sculpt OS`) | seL4 | Redox |
|---|---|---|---|---|---|---|
| **Isolation** | Hybrid: `rbt-compiler`-attested `.rbo` in ring-0 (capability-only + moving GC) and untrusted/foreign code in ring-3 `UmSandbox` (`CodeRx`, `DualCodeWx` W^X, `PrivateRwNx`, no `RWX`). | Software-isolated processes (SIPs) in ring-0 using `M#`/Sing# + `Bartok` compiler safety; hardware protection optional/disabled in base model. | Strictly ring-3 microkernel processes with separate VMAR address spaces and Zircon handles. | Ring-3 microkernel-agnostic components (runs on seL4, NOVA, Fiasco.OC, Linux); hardware address spaces. | Strictly ring-3 processes enforced by formally verified kernel page tables and CSpace/VSpace caps. | Ring-3 processes; memory-safe Rust kernel, conventional MMU isolation. |
| **Lifetime & Budgets** | Recursive `Domain` tree (`os/um_sandbox.fs`): `derive` carves memory, sandbox, and thread budgets; transitive cascade teardown; `AdoptCap` cycle-checked reparenting; `handover` self-replacement. | SIP lifetime tied to parent/channel ownership; linear types enforce exchange-heap reclamation. | Component Framework lifecycle (start/stop/destroy) + Zircon `Job` hierarchy with kill signals and resource limits. | Recursive parent-to-child resource donation (RAM, CPU, caps) and nested Sculpt desktops with deterministic session teardown. | Explicit capability derivation trees (CDT); `revoke` cascades over untyped memory, forcing explicit caller-managed resource pools. | Conventional POSIX process tree (`fork`/`exec`/`waitpid`), signals, and global kernel allocator. |
| **IPC / RPC** | `CapRpc` (`os/cap_rpc.fs`) typed generation-safe invocation, method discovery, bounded pipelining, opaque handle transfer, frozen zero-copy `FrozenBuf` grants; `AppCaps` (`os/app_caps.fs`) format-agnostic handle port. | Typed bidirectional contracts (`.contract` / Sing#) over linear exchange-heap channels with compile-time protocol state-machine checks. | Zircon channels/FIDL (schema-compiled typed RPC, async, handle transfer) + component routing manifests. | Synchronous/async RPC sessions mediated explicitly by parent policies; zero global service registry. | Minimal synchronous IPC endpoints + notifications + shared memory; no built-in RPC IDL or discovery (left to userland). | Scheme-based VFS-like IPC (`url:` schemes) and conventional Unix sockets/pipes via `relibc`. |
| **Storage** | Dual model: crash-safe 4 KiB `BlockLease` (`os/block_lease.fs`) + `BlockPool` (`os/block_pool.fs`) with `OwnerGrant`/`SessionGrant` revocation for DBs/WALs, plus capability-scoped `VfsScope` (`os/vfs_scope.fs`) over transactional JFS. | Object/extent stores and manifests; avoided legacy POSIX file hierarchies for app isolation. | `fshost` / `fxfs` / `minfs` exposed as namespace directory capabilities routed per component. | Block session capabilities (`Block::Session`) partitioned explicitly; nested VFS routers per component/subsystem. | No kernel storage policy; userland servers carve untyped/device caps into block/FS services. | Conventional POSIX filesystem (`RedoxFS`) mounted in a global namespace with Unix permissions. |
| **Packages** | Content-addressed immutable `Packages/1` + `PackageStoreAdmin/1` (`os/packages.fs`) over `BlockPool` (Nix-style closures, **no global `/nix/store`**). Provenance separates `TrustedManagedRbo` from `UntrustedArtifact`. | Immutable signed manifests and statically linked/pre-verified assembly closures installed into system store. | `pkgfs` / `pkg-resolver` serving Merkle-verified immutable package blobs per component URL. | Depot archives (`pkg`, `src`, `raw`) verified by pubkeys; Sculpt selects/upgrades components dynamically from depot. | Policy-neutral; external distros/frameworks (e.g. CAmkES, LionsOS) compose static or Nix-built images. | Conventional package manager (`pkgutils`) installing into mutable global paths (`/usr`, `/bin`). |
| **Compiler TCB** | **Yes for ring-0 `.rbo`:** `rbt-compiler` (`RBTGCTB1` GC maps, no `Raw`/MMIO primitives) is in the TCB for `TrustedManagedRbo`. **No for ring-3 `UmSandbox`:** untrusted compilers/JITs (`.NET`, `rbt-media`, `BLV4SNAP`) rely on hardware MMU/W^X. | **Core TCB:** `Bartok` / `M#` compiler and runtime verifier must be sound for all ring-0 SIPs to remain isolated. | Outside the kernel TCB (Zircon relies on hardware MMU, not source language safety). | Outside the kernel TCB (relies on microkernel MMU isolation). | Outside the kernel TCB (C implementation formally verified to binary level against abstract spec). | Outside process-isolation TCB (Rust reduces kernel memory-safety bugs, not userland trust). |
| **Current Gaps** | No formal proofs (unlike seL4); no linear/session-typed IPC compiler checks (unlike Sing#); `rbt-compiler` attestation/signing not yet cryptographically enforced end-to-end; single-kernel moving GC pauses and legacy static `os/web_*` entries still being retired; multi-core IPC/capability paths still maturing. | Historical research systems; limited third-party/legacy runtime compatibility and no open production ecosystem. | Heavy runtime/build footprint; component routing complexity; limited bare-metal consumer hardware reach compared to Linux. | Smaller app/driver ecosystem; synchronous IPC overhead on certain microkernels; manual policy wiring for complex apps. | Steep userland engineering cost (memory/scheduling frameworks not built in); small driver/desktop ecosystem. | POSIX/Unix ambient authority model inherits classic confused-deputy and mutable-prefix package risks. |

---

## Key Contrasts

### Midori / Singularity (`M#` + `Bartok`)
Singularity and Midori proved that compiler-enforced safety plus explicit ownership can isolate processes in ring-0 without address-space switches on every IPC, at the cost of putting a complex optimizing compiler and runtime inside the TCB and restricting software to a single language family. `rbt-os` adopts a **hybrid** split: trusted F# libraries compiled by `rbt-compiler` (`TrustedManagedRbo`) get low-overhead ring-0 execution with private moving GC heaps and `CapRpc`/`AppCaps`, while everything else—C codecs (`rbt-media`), `.NET` / RyuJIT, and the Browser `BLV4SNAP` Document VM—is explicitly treated as an `UntrustedArtifact` confined to ring-3 `UmSandbox` with hardware W^X (`DualCodeWx`).

### Fuchsia (`Zircon` + Component Framework + `pkgfs`)
Fuchsia pairs a capability microkernel (`Zircon`) with declarative component routing and Merkle-verified immutable packages (`pkgfs`). `rbt-os` shares the rejection of ambient authority and the push toward content-addressed immutable closures, but differs in two deliberate ways: (1) apps and databases get direct raw 4 KiB `BlockLease` grants with `OwnerGrant`/`SessionGrant` revocation rather than routing everything through POSIX-like directory handles, and (2) `Packages/1` is owned by Home or a nested desktop over a `BlockPool` rather than being a single privileged OS service.

### Genode (`Sculpt OS`)
Genode is the closest living cousin to `rbt-os`'s resource model. Sculpt OS demonstrates recursive resource budgets, nested desktops, explicit session revocation, and dynamic component composition without a global service registry. `rbt-os` brings the same recursive shape into `Domain` (`derive`, cascade teardown, `AdoptCap`, `handover`), Home/nested desktops (`docs/native-apps-and-graphics.md`), and per-desktop `Packages/1` providers, while adding native managed-F# execution for trusted libraries and apps.

### seL4
seL4 sets the bar for formally verified kernel correctness and airtight capability derivation/revocation trees. `rbt-os` makes no formal-verification claims today; its capability design borrows seL4's discipline of explicit, non-ambient grants and Nix-style immutable closures (without a global `/nix/store` path namespace), prioritizing a self-contained pure-F# stack where kernel, desktop, libraries, and tooling evolve together.

### Redox
Redox is the cleanest architectural foil: a memory-safe kernel written in Rust, but paired with a conventional POSIX compatibility layer (`relibc`), mutable global filesystem paths, and URL-scheme IPC. Rust eliminates broad classes of kernel memory-corruption bugs without removing ambient process authority, confused-deputy risks, or mutable package prefixes. `rbt-os` takes the opposite bet—replacing POSIX ambient authority and mutable `/usr` layouts with `Domain`, `BlockLease`, `VfsScope`, `Packages/1`, and `CapRpc`/`AppCaps`, even though its language-safe ring-0 path carries a compiler TCB.

---

## Benchmark Targets (`os/cap_bench.fs`)

To keep architecture discussions grounded in measured KVM costs rather than intuition, [`os/cap_bench.fs`](../os/cap_bench.fs) provides an opt-in microbenchmark suite gated on `fw_cfg` `opt/fsc/cap-bench`. It emits `[CAP-BENCH]` lines using `cycles ()` / `cyclesToNs` and `tscPerUs` on Intel KVM:

| # | Metric | Workload | Target Output | Live `vst` KVM Result |
|---|---|---|---|---|
| 1 | **`UmSandbox` ring-3 `syscall` round-trip** | Single `CodeRx` page looping `syscall; jmp -4`, 1,000 iterations via `resumeWithGate` | median / p90 / worst (cycles & ns) | _TBD (run `opt/fsc/cap-bench` on `vst`)_ |
| 2 | **`BlockLease` 4 KiB read & write** | RAM backend, 1,000 sequential 4 KiB writes + 1,000 reads | ns/op & MiB/s | _TBD (run `opt/fsc/cap-bench` on `vst`)_ |
| 3 | **`Packages/1` `resolve` + `openAsset`** | RAM backend, 1 KiB asset, 500 iterations | us/op (plus ns/op) | _TBD (run `opt/fsc/cap-bench` on `vst`)_ |
| 4 | **`AppCaps` `invoke` dispatch** | Active handle lookup + handler call, 10,000 iterations | cycles/op & ns/op | _TBD (run `opt/fsc/cap-bench` on `vst`)_ |

Suite completion prints `[CAP-BENCH] DONE`.
