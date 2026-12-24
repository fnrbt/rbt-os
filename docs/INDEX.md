# rbt-os Documentation Index

Central outline for `rbt-os` documentation. Design chapters come first; usage and developer guides will be filled in as interfaces stabilize.

Existing documents are linked directly. Planned sections carry brief topic notes and source pointers.

---

## 1. Core Capability Model & Process / Domain Tree
- [comparisons.md](comparisons.md) — comparison of `rbt-os` against Midori/Singularity, Fuchsia, Genode/Sculpt, seL4, and Redox, plus `os/cap_bench.fs` benchmark targets.
- [trusted-code-and-loading.md](trusted-code-and-loading.md) — coequal managed (ring-0) vs. user (ring-3) processes, kernel capability table brand bits (`FrozenBuf`/`BoxImage`/`TrustedRbo`), boot-once `RboMinter`, private-store boot re-minting (no PKI/signing), format-blind capability loaders, and `NoAllocSysV` (`RBTAOTM1` v3).
- **No ambient authority:** processes receive only explicit, revocable capability grants from their launcher.
- **Trust boundary (`rbt-compiler` in the TCB):** safe language-secured `.rbo` outputs (no kernel `Raw`/MMIO primitives, valid `RBTGCTB1` GC maps, attested by a trusted `rbt-compiler`) may run natively in ring-0 with capability-only authority. All non-`rbt-compiler` binaries and dynamic JIT outputs (`.NET`, `rbt-media`, Browser `BLV4SNAP` Document VM) are untrusted artifacts confined to ring-3 `UserProcess`.
- **Hierarchical `Domain` tree** ([`os/user_process.fs`](../os/user_process.fs)):
  - `derive`: carves memory and user process budgets strictly from parent, attenuates rights (`CanDerive`, `CanSpawn`, `CanHandover`).
  - **Default lifetime:** children die with their parent via transitive cascade teardown.
  - **`AdoptCap` reparenting** (`mintAdopt`, `reparentProcess`, `reparentDomain`): cycle-checked, budgeted transfer into another live `Domain` that explicitly consents.
  - **`handover` self-replacement:** atomically promotes a direct child into the caller's seat while retiring the caller and reaping siblings (gated by `CanHandover`).
- **App vs. instance lifetime:** the kernel enforces process/session teardown only; Home/desktop composes app `Profile` and instance lifetimes out of durable leases and ephemeral session grants ([`home-protocol.md`](home-protocol.md), [`os/app_manager.fs`](../os/app_manager.fs), [`os/desktop_home.fs`](../os/desktop_home.fs), [`docs/native-apps-and-graphics.md`](native-apps-and-graphics.md)).

## 2. IPC & Capability RPC
- **`CapRpc`** ([`os/cap_rpc.fs`](../os/cap_rpc.fs)): typed, generation-safe capability invocation, method discovery, pipelining, and opaque handle transfer over kernel endpoints (no ambient registry or global namespace).
- **`AppCaps`** ([`os/app_caps.fs`](../os/app_caps.fs)): format-agnostic bounded, generation-tagged capability port (`CapPort`) for dynamically loaded `.rbo` apps (`Net`, `BlockLease`, `VfsScope`, `UserProcess`, `Gpu`, `Audio`, `Fonts`, `TrustAnchors`, `Clock`, `Custom`).
- **Case study — Dinah as dynamic RPC usage** ([`docs/native-apps-and-graphics.md`](native-apps-and-graphics.md), [`os/env_app.fs`](../os/env_app.fs), [`user/dinah/`](../user/dinah/)):
  - Dynamic method-signature discovery by name over `CapRpc` (`describe`, `lookup`, `invoke`).
  - Separating `open` (remote worker handle) vs. `load` (local scalar call, never exposing native pointers to ring-3).
  - Lifetime across moving GC collections and table reuse, plus signed 63-bit payloads distinct from error status.
  - Shape-cached capability shell (`user/dinah/cap_shell.dinah`, `os/dinah_shell.fs`): promotes `shape(...)` auto-slot-caching + promise pipelining with capability arguments and >64B text/bytes without coupling two GC heaps.

## 3. Packages, Apps, Profiles & `AppManager/1`
- **Apps, Profiles & `AppManager/1`** ([`home-protocol.md`](home-protocol.md), [`os/app_manager.fs`](../os/app_manager.fs), [`os/desktop_home.fs`](../os/desktop_home.fs), [`os/mobile_home.fs`](../os/mobile_home.fs)):
  - **`Package` → `Profile` → `Instance`:** apps are inert, immutable, content-addressed `Package` bundles in `Packages/1` (zero ambient authority, zero mutable state); a **`Profile`** binds a `Package` to attenuated grants and durable storage leases, transparently provisioned on first launch (`gen=1`) with explicit `reset` and `createProfile`; an **`Instance`** is a live process/Domain running inside a caller-supplied `GpuPort`.
  - **Home is defined by holding `AppManager/1` (pass-through by default):** root `DesktopHome` builds the root `AppManager/1` provider from generic `BootEnv`; `AppManager.serveLoop` dynamically mints fresh pass-through `AppManager/1` lanes (`AppManager.mintClient`) on demand for any app requesting `AppManager/1` (including recursive `MobileHome` and `Dinah REPL`), attenuating only with an explicit policy reason (e.g. `Containers` scoped to activating `"browser"`); any Home or normal app is free to implement or wrap `AppManager/1` itself to expose private apps, hide upstream apps, or host sub-apps under itself.
  - **Virtualized OS services by convention (`ProfileStore/1`):** apps only see normal OS service capabilities (`Display` in handed `GpuPort`, raw `Blocks`/`BlockLease`, `PrivateDir`/`VfsScope` with `VfsScope.memStore` fallback, `Config` `config.kv`, optional `Db`, interceptable `Net`, `Fonts/1`, `Clock`) and know nothing about profiles. Persistence happens solely because `AppManager/1` binds durable backing grants (`BlockPool` volumes + `VfsScope` directories provisioned lazily on first launch and revoked/zeroed on `reset`) to the `Profile` via [`os/profile_services.fs`](../os/profile_services.fs).
  - **Dynamic `.rbo` app packages (`Packages/1` + `PkgAppHost`):** [`os/pkg_app_host.fs`](../os/pkg_app_host.fs) loads `RBP1` `.rbo` bundles resolved from `Packages/1` via `ManagedLink.prepareSingle` + `rtManagedOpenSized`. [`user/apps/pkg_notes/App.fs`](../user/apps/pkg_notes/App.fs) (*Notes (.rbo)*) is compiled completely outside `os/files.txt`, committed with `TrustedManagedRbo` provenance, and launched dynamically on demand; the follow-up step peels the remaining showcase apps and `DesktopHome` itself out of `os/files.txt`.
- **`.rbo` multi-library dynamic loader** ([`os/rbo.fs`](../os/rbo.fs), [`os/managed_link.fs`](../os/managed_link.fs)):
  - `ManagedLink.prepareBundle` (1–32 dynamically named guest `.rbo` libraries + stubs/runtime, exact per-guest `__rbt_functable` and `.rodata` slices, cross-guest exported resolution, duplicate/forward-dependency/safepoint checks).
  - Zero hard-coded HTTP/TLS/app logic in the OS kernel; libraries (`rbt-http`, `rbt-tls`, `rbt-crypto`, `Rbt.Stdlib`) load as ordinary `.rbo` packages.
- **Root `Packages` provider (owned by Home/distro, never the kernel):**
  - Content-addressed immutable store (Nix-store model without ambient `/nix/store` paths). Any parent or nested desktop can run its own provider over a `BlockLease`.
  - **Runtime read-only interface (`Packages/1`):** `resolve` (closure-scoped), `manifest` (distinguishes `TrustedManagedRbo` provenance from `UntrustedArtifact`), `list`, `openAsset` → immutable zero-copy `FrozenBuf` (plus optional read-only `VfsScope` projection).
  - **Admin write interface (`PackageStoreAdmin/1`, installer-only):** `stage` (writable scratch), `commit` (seal immutable + content-addressed), `bind` (atomic profile closure switch / rollback).
  - **Note on provenance:** `rbt-compiler` holds a special TCB role for emitting `TrustedManagedRbo` packages (eligible for native ring-0 execution via `ManagedLink`); an arbitrary `.rbo` from an untrusted source or any other compiler/runtime is treated as `UntrustedArtifact` and restricted to ring-3 `UserProcess`.
- [packages-and-toolchains.md](packages-and-toolchains.md) — empirical toolchain lab testing Python/Dotnet/Node/BEAM/JVM/NativeAOT/`user/libc` against immutable read-only `Packages/1` closures (`os/pkg_loader_probe.fs`, `scripts/test_pkg_toolchains.py`).
- **Wrapping language package managers** (planned design note):
  - Cleanly hostable read-only runtime + install-time commit: native `rbt` (`.rbo`), `.NET` / NuGet (`AssemblyLoadContext` + TPA over `Packages/1`), JS / ESM / Deno / pnpm, Python (`uv` / wheels via `MetaPathFinder` / `zipimport`), JVM (`.jar` `ClassLoader`), Rust (`cargo`), Go (`go mod`), Wasm components.
  - Requiring a builder user process (cannot run with ambient authority): `apt`/`dpkg`/`rpm`/`pacman` (assume mutable global `/usr`), live self-mutating installs (`pip install` / `npm install -g` / `conda` in place), and build-on-install native hooks (`node-gyp`, C `sdist`, arbitrary `postinstall` scripts).

## 4. Storage & Persistence
- **Why raw blocks for databases:** apps like IndexedDB, B+ trees, WAL stores, and HTTP caches map directly to 4 KiB blocks without double-journaling over a filesystem.
- **`BlockLease`** ([`os/block_lease.fs`](../os/block_lease.fs)): crash-safe double-buffered superblock + metadata table (IEEE CRC-32), zero-on-alloc/free, `Pool` / `OwnerGrant` (Home) vs. revocable `SessionGrant` (running instance), plus RAM backend for ephemeral/private sessions.
- **`BlockPool`** ([`os/block_pool.fs`](../os/block_pool.fs)): persistent named volume catalog stored on reserved volume `1L` (`provisionVolume`, `openOwner`, `uninstallVolume` with immediate session revocation and block reclamation).
- **`VfsScope`** ([`os/vfs_scope.fs`](../os/vfs_scope.fs)): capability-scoped per-process directory/file service over transactional JFS (strict containment, narrowing, byte/entry quotas, generation revocation) for user-visible files, downloads, and compatibility projections.
- **`SshFs/1` remote capability filesystem** ([`user/ssh_term/Sftp.fs`](../user/ssh_term/Sftp.fs), [`os/sshfs.fs`](../os/sshfs.fs)): pure-F# SFTP v3 client exposed as a strictly rooted, attenuable, revocable `CapRpc` remote FS for clean host↔guest file sharing.

## 5. Foreign & Untrusted Runtimes
- **Format-agnostic ring-3 execution** ([`os/user_process.fs`](../os/user_process.fs), [`os/usermode.fs`](../os/usermode.fs), [`os/um_section.fs`](../os/um_section.fs)):
  - Kernel has no ELF/PE/`BLV4SNAP` loader policy; launchers map `CodeRx`, `DualCodeWx` (host RW alias / guest RX-only hardware W^X), and `PrivateRwNx` pages and handle `syscall` traps.
- **Browser Document VM (`BLV4SNAP`)** (owned by the `browser` repo: `browser/platform/src/SnapshotLoader.fs`): unified F# HTML/CSS/DOM/layout/paint + JS + Wasm heap with `ImportSlots` syscall trampolines.
- **Capability-scoped POSIX libc (`user/libc`)** ([`user/libc/build_musl_sysroot.sh`](../user/libc/build_musl_sysroot.sh), [`user/libc/rbt_posix.h`](../user/libc/rbt_posix.h), [`user/libc/rbt_dl.h`](../user/libc/rbt_dl.h), [`tools/rbt-posix-sdk/README.md`](../tools/rbt-posix-sdk/README.md)): freestanding musl 1.2.5 port + capability-scoped libc (`vfork`/`posix_spawn` with no CoW `fork()`, scoped `VfsScope`/`Packages/1` mounts, `futex` pthreads, `ucontext_t` signals `0x101F..0x1021`, `MemPipe` `0x1022`, strict-W^X `dlopen`) for native ring-3 runtimes (`.NET`, OpenJDK, BEAM, CPython, `rbt-media`). No POSIX shell or userland (`bash`, `sed`, `make`) is shipped in `rbt-os`; build systems stay in Linux/Podman `rbt-posix-sdk` containers (hosted in the Linux service VM) that cross-compile native strict-W^X ring-3 ELFs with a full POSIX shell.
- [dotnet-on-rbt.md](dotnet-on-rbt.md) — CoreCLR / NativeAOT as an ordinary ring-3 package over `UserProcess` (multi-thread shared CR3 + `futex`, dynamic page `protect` + `#PF` upcall, W^X commit), minimal capability PAL, `AssemblyLoadContext` over `Packages/1`, and capability-backed `System.Native` (`VfsScope`, `netsvc`).
- [docker-vm-and-ports.md](docker-vm-and-ports.md) — capability-scoped dedicated Linux Docker VM (`virtio-vsock` / `virtio-fs` / `BlockLease`) and 10-runtime port strategy matrix.
- [linux-compartments-and-flatpak.md](linux-compartments-and-flatpak.md) — `LinuxRun/1` Linux service VM (Podman + Flatpak), persistent/ephemeral `HvCow` compartments, read-only `Packages/1` `/nix/store` closures, forced SSD title bars over `RWL1` `virtio-vsock`, and Linux Manager UI.

## 6. Graphics, Compositor, Input, Audio & Media
- [home-protocol.md](home-protocol.md) — `Package` → `Profile` → `Instance` model, `AppManager/1` capability (what makes an app a Home; wrapping/attenuating/private app trees), and `DesktopHome` / recursive `MobileHome` symmetry.
- [native-apps-and-graphics.md](native-apps-and-graphics.md) — native F# apps, Home/nested desktops, recursive graphics, display vs. render grants.
- Render-grant seam: [`os/gpu_render_seam.fs`](../os/gpu_render_seam.fs), compositor [`os/gpu_comp.fs`](../os/gpu_comp.fs), media worker [`os/media.fs`](../os/media.fs).
- Hardware roadmaps & testing:
  - [linux-oracle-policy.md](linux-oracle-policy.md) — oracle-exhaustion stop criteria, ban on source-grep tests, and current driver maintenance status.
  - [amd_gpu_roadmap.md](amd_gpu_roadmap.md)
  - [intel_roadmap.md](intel_roadmap.md)
  - [fake_gpu_qemu.md](fake_gpu_qemu.md)

## 7. Networking
- OS layer exposes capability-scoped transport only (`netsvc`, TCP, IPv6, UDP, DNS, NIC drivers).
- Protocol libraries (`rbt-http`, `rbt-tls`, `rbt-crypto`, `rbt-webrtc`) are standalone F# libraries kept in lockstep between Forge releases and any pinned/sibling consumers — not OS internals.
- Native SSH + Terminal app ([`os/ssh_term_app.fs`](../os/ssh_term_app.fs), [`user/ssh_term/`](../user/ssh_term/)): capability-isolated `rbt-term v0.2.0` + `rbt-ssh v0.2.2` client over `netsvc` TCP and `Fonts/1` monospace, with `ITermTransport` seam ready for `Rbt.Term.Protocol` v2 persistent connections.
- *(Cleanup note: legacy static `os/web_*` / `os/browser_app.fs` / `rbt-tls` entries in `os/files.txt` remain to be retired once dynamic `.rbo` app loading replaces them.)*

## 8. Compatibility & Virtualization
- **NT Compatibility Subsystem** ([`os/nt_session.fs`](../os/nt_session.fs), [`os/nt_services.fs`](../os/nt_services.fs), [`os/nt_vfs_bridge.fs`](../os/nt_vfs_bridge.fs), [`user/nt/`](../user/nt/)):
  - Scoped `VfsScope` directory bridge with strict NT path normalization (`\??\`, drive/UNC/ADS/traversal rejection).
  - 4 KiB `BlockLease` → 512-byte sector `DesktopDisk` adapter and deterministic teardown on `NtSession.retire`.
  - [nt-capability-symbiosis.md](nt-capability-symbiosis.md) — taming NT global state pollution via per-domain Object Manager namespaces, `Domain`-backed Job Objects, `\Device\RbtCap\*` virtual devices, Powerbox `VfsScope` file grants, ReactOS AMD64 PE32+ gap audit, and NT Environment Subsystem design ([`user/nt/nt_cap_bridge.fs`](../user/nt/nt_cap_bridge.fs)).
  - [blog/nt-capability-cure.md](blog/nt-capability-cure.md) — blog post foundation: *"Curing NT's Capability Model (Without Rewriting Windows Apps)"* — ring-3 ReactOS executive, two-level Model A/B cure, System Linux vs. System NT symmetry, Environment Subsystems, empirical gap check, and demo beats.
  - [win32-reactivity.md](win32-reactivity.md) — Win32 UI / reactivity design notes.
- **Hypervisor** ([`os/vmx.fs`](../os/vmx.fs), [`os/hv_*.fs`](../os/)):
  - Planned design chapter: VMX architecture, authority protocol, device assignment/IOMMU, virtual PCI/virtio/audio/input/GPU/network transports, COW block layers, and guest composition.

## 9. Runtime, Compiler & Hardware Foundations
- [BOOTSTRAP.md](BOOTSTRAP.md) — build graph, pinned toolchain, and bootstrap flow.
- [x86-gc.md](x86-gc.md) — x86-64 moving GC layout and safepoint design.
- [globals-design.md](globals-design.md) — per-process state and eliminating ambient globals.
- [dispatch_dump_format.md](dispatch_dump_format.md) — scheduler/dispatch dump format.
- [review-notes.md](review-notes.md) — review notes and architectural invariants.
- [handoff/](handoff/) — historical track handoff notes.

## 10. Usage & Developer Guides *(Planned)*
- Building `BOOTX64.EFI` and running live QEMU/KVM tests (local & `vst`).
- Writing and publishing a native `.rbo` F# app and multi-library bundle.
- Provisioning Home catalogs, `BlockPool` volumes, `VfsScope` grants, and `Packages/1` closures.
- Porting and packaging a foreign runtime / language package manager inside `UserProcess`.
- Debugging faults, GC pauses, IPC/capability denials, and GPU/network traces.
