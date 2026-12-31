# rbt-os Documentation Index

Central outline for `rbt-os` documentation. Design chapters come first; usage and developer guides will be filled in as interfaces stabilize.

**Architecture paths:** [Deep-OS capability model](trusted-code-and-loading.md#6-pushing-the-capability-model-deep-into-the-os-itself) · [Syscall broker](#syscall-broker) · [Recursive environments](#recursive-environments) · [Immutable releases](#immutable-releases) · [Dev environment & toolchains](dev-environment-and-toolchains.md) · [Block libraries](#block-libraries) · [Shared libraries](#shared-libraries) · [SMP & shared-heap environments](smp-and-shared-heap-environments.md) · [Text input and IME](native-apps-and-graphics.md#text-input-and-ime) · [Rendering](#rendering) · [Video/1, virtio-fs & Waydroid](video-codec-virtiofs-and-waydroid.md) · [NT execution](#nt-execution) · [ARM64 bringup](arm64-bringup.md). Each distinguishes working interfaces from planned extensions.

---

## 1. Core Capability Model & Process / Domain Tree
- [comparisons.md](comparisons.md) — comparison of `rbt-os` against Midori/Singularity, Fuchsia, Genode/Sculpt, seL4, and Redox, plus `harness/probes/cap_bench.fs` benchmark targets.
- [trusted-code-and-loading.md](trusted-code-and-loading.md) — managed (ring-0, W^X by design) vs. user (ring-3, capability-sandboxed private userland memory) processes, `FrozenBuf`/`BoxImage`/`TrustedRbo`, boot-once `RboMinter`, private-store re-minting, **pushing the capability model deep into the OS itself**, verified Pure-PIC v4 `.rbo` + RELRO `.got` (54/54 PASS, 0 `.text` patches), and minimal `BOOTX64.EFI` + `RPK1`/signed `OsGeneration` + zero-copy `PackageRead` (role 16) loadable `.rbo` hardware drivers (`os/driver_loader.fs`, 81/81 PASS). Signing a release does **not** mint native execution authority.
- **No ambient authority:** processes receive only explicit, revocable capability grants from their launcher.
- **Trust boundary (`rbt-compiler` in the TCB):** safe language-secured `.rbo` outputs (no kernel `Raw`/MMIO primitives, valid `RBTGCTB1` GC maps, attested by a trusted `rbt-compiler`) may run natively in ring-0 with capability-only authority. All non-`rbt-compiler` binaries and dynamic JIT outputs (`.NET`, `rbt-media`, Browser `BLV4SNAP` Document VM) are untrusted artifacts confined to ring-3 `UserProcess`.
- **Hierarchical `Domain` tree** ([`os/user_process.fs`](../os/user_process.fs)):
  - `derive`: carves memory and user process budgets strictly from parent, attenuates rights (`CanDerive`, `CanSpawn`, `CanHandover`).
  - **Default lifetime:** children die with their parent via transitive cascade teardown.
  - **`AdoptCap` reparenting** (`mintAdopt`, `reparentProcess`, `reparentDomain`): cycle-checked, budgeted transfer into another live `Domain` that explicitly consents.
  - **`handover` self-replacement:** atomically promotes a direct child into the caller's seat while retiring the caller and reaping siblings (gated by `CanHandover`).
- **App vs. instance lifetime:** the kernel enforces process/session teardown; [Home](../user/home/DesktopHome.fs) composes durable profiles and ephemeral instance grants ([Home protocol](home-protocol.md), [app manager](../user/home/app_manager.fs)).

### Syscall broker

A parent can bind a ring-3 child to a broker at creation. Delegated rights determine who may choose another broker. [UserProcess](../os/user_process.fs) stops the calling thread and delivers its trap directly to the selected endpoint, not through every ancestor. Only a live endpoint can answer the outstanding ticket, and only once. Losing the broker never restores native dispatch.

The [supervision probes](../harness/probes/user_process_probe.fs) use a broker mailbox (`ToMailbox`). [NT execution](#nt-execution) uses a different delivery path (`ToHolder`): the pager delegates application address spaces to a [host with a supervision lease](../os/usermode.fs).

### Recursive environments

Capabilities go all the way down. An environment root is the set of grants a parent hands one child at [bootstrap](../lib/protocols/Environment.protocol.fs), not a global object to look up. The child can use those grants, re-export narrower endpoints and [launch](../lib/protocols/Launch.fs) children of its own from its remaining budget. A role ID names a contract and conveys no authority. See [service blocks and authority](../os/ARCHITECTURE.md) and the [hypervisor](../os/HYPERVISOR.md).

- **Physical root:** constructs the first grants from real CPUs, RAM and devices.
- **Managed/trusted child:** runs in ring 0 with its own heap and explicit grants. The compiler and loader enforce the boundary, not page tables.
- **Isolated process:** runs in ring 3 with its own address space. It inherits narrowed grants from its parent.
- **VM:** boots its own kernel, which builds a local root from assigned vCPUs, guest RAM and granted endpoints.

| Resource | Physical root | Isolated process | VM |
| --- | --- | --- | --- |
| CPU | Schedules hardware CPUs | Inherits a scoped scheduling grant | Schedules its assigned vCPUs locally |
| Memory | Allocates physical pages | Inherits a page budget and mappings | Manages its guest RAM locally |
| Blocks | Owns devices and carves leases | Receives a private block lease | Receives a private block lease |

- **State is orthogonal to isolation:** a process or a VM can be durable or disposable. That depends on the lease it receives, not on the boundary around it.
- **Testing a generation:** a userspace-only change can run as an isolated process. A kernel change needs a VM or a trial boot. The program declares its minimum isolation; if that is unavailable the launch fails rather than silently downgrading.
- **Working today:** [RingLink](../os/ring_link.fs) between processes on one kernel, ring-3 [`UserProcess`](../os/user_process.fs) and [Linux VMs](../os/HYPERVISOR.md#linux-desktop-sessions).
- **IN DEVELOPMENT:** a cross-VM ring with mapped buffers and mediated authority; one content-addressed store with pinned current, previous and preview generations; direct boot of a native RBT guest. None of these is implied by the working pieces above.

## 2. IPC & Capability RPC
- **[RingLink](../os/ring_link.fs)** connects isolated ring-3 peers with a single-producer/single-consumer queue in each direction, role-restricted mappings and immutable buffer grants. Already-running peers can exchange inline records without a syscall. Waiting, waking a stopped peer, transferring grants and closing a lane are separate operations. See the [two-root isolation probe](../os/ring_link_probe.fs).
- **`CapRpc`** ([`os/cap_rpc.fs`](../os/cap_rpc.fs)): typed, generation-safe capability invocation, method discovery, pipelining, and opaque handle transfer over kernel endpoints (no ambient registry or global namespace).
- **`AppCaps`** ([`user/components/app_caps.fs`](../user/components/app_caps.fs)): format-agnostic bounded, generation-tagged capability port (`CapPort`) for dynamically loaded `.rbo` apps (`Net`, `BlockLease`, `VfsScope`, `UserProcess`, `Gpu`, `Audio`, `Fonts`, `TrustAnchors`, `Clock`, `Custom`).
- **Case study — Dinah as dynamic RPC usage** ([`docs/native-apps-and-graphics.md`](native-apps-and-graphics.md), [`user/components/env_app.fs`](../user/components/env_app.fs), [`user/dinah/`](../user/dinah/)):
  - Dynamic method-signature discovery by name over `CapRpc` (`describe`, `lookup`, `invoke`).
  - Separating `open` (remote worker handle) vs. `load` (local scalar call, never exposing native pointers to ring-3).
  - Lifetime across moving GC collections and table reuse, plus signed 63-bit payloads distinct from error status.
  - Shape-cached capability shell (`user/dinah/cap_shell.dinah`, `os/dinah_shell.fs`): promotes `shape(...)` auto-slot-caching + promise pipelining with capability arguments and >64B text/bytes without coupling two GC heaps.

## 3. Packages, Apps, Profiles & `AppManager/1`
- **Apps, Profiles & `AppManager/1`** ([`home-protocol.md`](home-protocol.md), [app manager](../user/home/app_manager.fs), [Desktop Home](../user/home/DesktopHome.fs), [Mobile Home](../user/home/MobileHome.fs)):
  - **`Package` → `Profile` → `Instance`:** apps are inert, immutable, content-addressed `Package` bundles in `Packages/1` (zero ambient authority, zero mutable state); a **`Profile`** binds a `Package` to attenuated grants and durable storage leases, transparently provisioned on first launch (`gen=1`) with explicit `reset` and `createProfile`; an **`Instance`** is a live process/Domain running inside a caller-supplied `GpuPort`.
  - **Home is defined by holding `AppManager/1` (pass-through by default):** root `DesktopHome` builds the root `AppManager/1` provider from generic `BootEnv`; `AppManager.serveLoop` dynamically mints fresh pass-through `AppManager/1` lanes (`AppManager.mintClient`) on demand for any app requesting `AppManager/1` (including recursive `MobileHome` and `Dinah REPL`), attenuating only with an explicit policy reason (e.g. `Containers` scoped to activating `"browser"`); any Home or normal app is free to implement or wrap `AppManager/1` itself to expose private apps, hide upstream apps, or host sub-apps under itself.
  - **Profile storage:** [Home](../user/home/AppStorage.fs) selects temporary or persistent backing and mints a separate session per client. [ProfileStore/1](../user/home/profile_services.fs) exposes bounded block I/O and project operations, not application records.
  - **Dynamic `.rbo` app packages (`Packages/1` + `PkgAppHost`):** [`user/packages/pkg_app_host.fs`](../user/packages/pkg_app_host.fs) loads `RBP1` `.rbo` bundles resolved from `Packages/1` via `ManagedLink.prepareSingle` + `rtManagedOpenSized`. [`user/apps/pkg_notes/App.fs`](../user/apps/pkg_notes/App.fs) (*Notes (.rbo)*) is compiled completely outside `os/files.txt`, committed with `TrustedManagedRbo` provenance, and launched dynamically on demand; the follow-up step peels the remaining showcase apps and `DesktopHome` itself out of `os/files.txt`.
- **`.rbo` multi-library dynamic loader** ([`os/rbo.fs`](../os/rbo.fs), [`os/managed_link.fs`](../os/managed_link.fs)):
  - `ManagedLink.prepareBundle` (1–32 dynamically named guest `.rbo` libraries + stubs/runtime, exact per-guest `__rbt_functable` and `.rodata` slices, cross-guest exported resolution, duplicate/forward-dependency/safepoint checks).
  - Zero hard-coded HTTP/TLS/app logic in the OS kernel; libraries (`rbt-http`, `rbt-tls`, `rbt-crypto`, `Rbt.Stdlib`) load as ordinary `.rbo` packages.
- **Root `Packages` provider (owned by Home/distro, never the kernel):**
  - Content-addressed immutable store (Nix-store model without ambient `/nix/store` paths). Any parent or nested desktop can run its own provider over a `BlockLease`.
  - **Runtime read-only interface (`Packages/1`):** resolve only within the granted closure. Two apps can share one immutable dependency without sharing a directory, a profile or the store. The [app loader](../user/packages/pkg_app_host.fs) can consume a package view directly; a read-only `VfsScope` projection is optional.
  - **Admin write interface (`PackageStoreAdmin/1`, installer-only):** `stage` (writable scratch), `commit` (seal immutable + content-addressed), `bind` (atomic profile closure switch / rollback).
  - **Note on provenance:** `rbt-compiler` holds a special TCB role for emitting `TrustedManagedRbo` packages (eligible for native ring-0 execution via `ManagedLink`); an arbitrary `.rbo` from an untrusted source or any other compiler/runtime is treated as `UntrustedArtifact` and restricted to ring-3 `UserProcess`.
- [dev-environment-and-toolchains.md](dev-environment-and-toolchains.md) — 3-tier CoW developer storage (`PackageRead` immutable CAS + 4-root race-free GC, snapshottable `Workspace` source-only volume, `Launch.Root`-bound `O(1)`-reclaimed `BuildArena` + `promoteToCas`), 2-stage supply-chain-safe fetch/build split (`NetAllow` Stage A -> `NetDeny` Stage B), 3 toolchain tiers (including `nix shell` inside Podman compartments over `virtio-fs`), **self-hosting OS-in-a-Window -> atomic reboot** development loop, and shell-free native RBT-OS coding agents (+ Quick-Reference card).
- [packages-and-toolchains.md](packages-and-toolchains.md) — empirical toolchain lab testing Python/Dotnet/Node/BEAM/JVM/NativeAOT/`user/libc` against immutable read-only `Packages/1` closures (`harness/probes/pkg_loader_probe.fs`, `scripts/test_pkg_toolchains.py`).
- **Wrapping language package managers** (planned design note):
  - Cleanly hostable read-only runtime + install-time commit: native `rbt` (`.rbo`), `.NET` / NuGet (`AssemblyLoadContext` + TPA over `Packages/1`), JS / ESM / Deno / pnpm, Python (`uv` / wheels via `MetaPathFinder` / `zipimport`), JVM (`.jar` `ClassLoader`), Rust (`cargo`), Go (`go mod`), Wasm components.
  - Requiring a builder user process (cannot run with ambient authority): `apt`/`dpkg`/`rpm`/`pacman` (assume mutable global `/usr`), live self-mutating installs (`pip install` / `npm install -g` / `conda` in place), and build-on-install native hooks (`node-gyp`, C `sdist`, arbitrary `postinstall` scripts).

### Immutable releases

A release names exact package versions and digests. [Desktop Home](../user/home/PackageDeployment.fs) can enroll a development signing key and repository via QEMU `fw_cfg`. Enrolled machines use a private [package partition](../user/home/PackageStorage.fs), not a JFS2 subtree. Without enrollment the demo uses RAM and does not contact the repository.

- [Publisher and client](../tools/package-release/) · [signed manifest and pull](../user/packages/package_release.fs) · [store and profile switch](../user/packages/packages.fs). Download missing **whole packages** only. Changing one asset changes its package; this is not a binary diff. A local rollback retains the highest accepted generation so an old network release cannot undo it.
- **Verified boundary:** [HTTP update tests](../scripts/test_package_release.py) and [cold-boot KVM tests](../scripts/storage/test_package_boot.py) cover reuse, bad signatures, replay, persistence and offline rollback. The cold-boot test supplies the same EFI on each boot. Switching a package profile neither replaces the boot image nor rolls back mutable user data.
- **Installed A/B updates:** an [installed disk](../user/home/InstalledDeployment.fs) keeps an EFI image and matching package closure per slot. An update needs two signatures from **independent keys**, one for packages and one for the boot image. It fills the inactive slot, and the [boot selector](../tools/boot-selector/selector.c) tries it once. The new desktop confirms health; otherwise the next boot falls back to the known-good slot. Rollback to the retained generation works offline and is itself a trial.
  - **Version 1 storage:** an update reuses packages already in the running store instead of downloading them, but each slot has a separate physical store and holds its own copy. The shared store is IN DEVELOPMENT.
  - **Tests:** [host update proof](../scripts/storage/test_installed_update.fsx) and [cold-boot KVM](../scripts/storage/test_installed_boot.py). This is distinct from [building live USB media](../scripts/make_usb_image.sh).
- **Version is not schema:** the host tells an app its package version, for example for the [Notes](../user/apps/pkg_notes/App.fs) title. It does not expose or select a storage schema; the app owns its schema and migrations.

## 4. Storage & Persistence

### Block libraries

A **capability** determines which blocks a caller may access. A **library** determines what those blocks mean. [BlockClient.Device](../lib/storage/BlockClient.fs) supplies capacity, block size, rights, liveness, read, write and flush. No global device name or mount is needed.

- [BlockGeom](../lib/storage/BlockGeom.fs) slices, concatenates and makes read-only views. [BlockCrypt](../lib/storage/BlockCrypt.fs) wraps another device with AES-256-XTS. Each result is a device again. Closing the encrypted view clears its key schedules without closing the parent. XTS provides confidentiality, **not** authentication.
- [Composition example](../scripts/test_block_geom.fsx): slice private grants, concatenate, encrypt, narrow the view and open a database. The test rebuilds the stack and checks persistence, sibling isolation and revocation.
- [JFS2](../lib/storage/Jfs2.fs) is a pure library for journaled files and directories over any `BlockClient.Device`; [jfs.fs](../services/storage/jfs.fs) is its OS adapter.
- [CowFs](../lib/storage/CowFs.fs) is a copy-on-write filesystem inside one `BlockTree`. Each operation commits data and metadata together, and named roots provide snapshots and writable branches. [NtFileService](../user/nt/NtFileService.fs) adds NT file semantics on top: handles, share modes, delete dispositions, links, streams and EAs. See the [CowFs](../scripts/storage/test_cow_fs.fsx) and [NT file](../user/nt/test_nt_file_service.fsx) tests.
- `BlockTree` below uses copy-on-write transactions. Its readers are volatile: they pin old pages only until released and do not survive reopen. Named snapshots are durable roots, and named writable branches start from an existing root; both share its immutable pages until a write copies the changed paths. The [package store](../user/packages/packages.fs) shares immutable objects directly on `BlockPool`; it is not built on `BlockTree`.

- **Why raw blocks for databases:** apps like IndexedDB, B+ trees, WAL stores, and HTTP caches map directly to 4 KiB blocks without double-journaling over a filesystem.
- **`BlockLease`** ([`services/storage/block_lease.fs`](../services/storage/block_lease.fs)): crash-safe double-buffered superblock + metadata table (IEEE CRC-32), zero-on-alloc/free, `Pool` / `OwnerGrant` (Home) vs. revocable `SessionGrant` (running instance), plus RAM backend for ephemeral/private sessions.
- **`BlockPool`** ([`services/storage/block_pool.fs`](../services/storage/block_pool.fs)): persistent named volume catalog stored on reserved volume `1L` (`provisionVolume`, `openOwner`, `uninstallVolume` with immediate session revocation and block reclamation).
- **Typed F# tables** ([`lib/database/database.fs`](../lib/database/database.fs)): `open Database`, then `let counts = table "counts" (pair text intCodec) int64Codec []`. Use `write db (fun tx -> put tx counts ("news", 7) 1L)` and `read db (fun tx -> get tx counts ("news", 7))` on a formatted or reopened `BlockTree` volume. Return `Ok` to commit all tables in a write or `Error` to abort. For a longer snapshot, pair `BlockTree.beginRead` with `BlockTree.finish`.
  - Declare `let byCity = index "city/v1" text (fun (p: Person) -> p.City)` and pass `[secondary byCity]` to `table`. `put` and `remove` maintain the index. `scanIndex tx people byCity (Some "A") (Some "B") (fun city id person -> true)` visits `[A,B)` in secondary then primary order; `scan` visits primary order. `None` means unbounded and `false` stops. The 1024-byte key limit includes names and framing. Keep codec IDs, ordered index declarations and projections stable; use a new table and copy rows to migrate.
- **[BlockTree](../lib/storage/block_tree.fs)** takes a [BlockClient.Device](../lib/storage/BlockClient.fs) with 4 KiB blocks. Use `BlockTree.format` only for new volumes, `BlockTree.openVolume` to reopen and `BlockTree.tryOpenVolume` to distinguish blank media. One owner per volume; share the handle across transactions. One writer can overlap readers, which pin old pages until released. Large values use overflow pages. Mount validates checksums and reconstructs free space.
  - Named roots persist across reopen; names are byte arrays. `createSnapshot db None name` captures the main root and `createBranch db (Some name) branch` makes a writable branch from a named root. Open one with `beginReadRoot` or `beginWriteRoot`, and remove it with `dropRoot`.
  - Commits write changed paths, flush, then publish and flush an alternate root. `Uncertain` means publication may have succeeded: stop using that handle and reopen before deciding whether to retry. Do not format on mount error. See [Desktop Home provisioning](home-protocol.md#transparent-first-launch-provisioning).
  - [Notes](../user/apps/pkg_notes/ProfileDatabase.fs) packages its own schema and database. [ManagedBlocks](../lib/storage/ManagedBlocks.fs) drives deterministic operations over the managed app ABI; [DatabaseAdapter](../services/storage/DatabaseAdapter.fs) adapts a local `BlockCap` or `SessionGrant`. `bash scripts/test_database.sh` covers both the storage algorithm and native execution. For the desktop test source `scripts/hostfiles.sh`, then run `python3 scripts/storage/test_profile_boot.py DESKTOP_EFI NOTES_RBO NEW_APP_IMAGE` in a KVM slot. The test writes only a temporary copy.
- **`VfsScope`** ([`lib/storage/VfsScope.fs`](../lib/storage/VfsScope.fs)): capability-scoped per-process directory/file service over transactional JFS (strict containment, narrowing, byte/entry quotas, generation revocation) for user-visible files, downloads, and compatibility projections. [`VfsMount.mount root path subtree`](../lib/storage/VfsMount.fs) layers one grant over a directory of another. [`services/storage/vfs_scope.fs`](../services/storage/vfs_scope.fs) holds only the `Blob/1` and `Vfs/1` transport adapters.
- **`SshFs/1` remote capability filesystem** ([SFTP](../user/ssh_term/Sftp.fs), [provider](../user/ssh_term/SshFs.fs)): a rooted, attenuable, revocable remote filesystem over `CapRpc`.

## 5. Foreign & Untrusted Runtimes
- **Format-agnostic ring-3 execution** ([`os/user_process.fs`](../os/user_process.fs), [`os/usermode.fs`](../os/usermode.fs), [`os/um_section.fs`](../os/um_section.fs)):
  - Kernel has no ELF/PE/`BLV4SNAP` loader policy; launchers map `CodeRx`, `DualCodeWx` (host RW alias / guest RX-only hardware W^X), and `PrivateRwNx` pages and handle `syscall` traps.
- **Browser Document VM (`BLV4SNAP`)** (owned by the `browser` repo: `browser/platform/src/SnapshotLoader.fs`): unified F# HTML/CSS/DOM/layout/paint + JS + Wasm heap with `ImportSlots` syscall trampolines.
- **Capability-scoped C environment (`rbt_c` / `librbt_c.so.1`) & POSIX cross-compile SDK (`tools/rbt-posix-sdk`):**
  - [smp-and-shared-heap-environments.md](smp-and-shared-heap-environments.md) — strict terminology (**C environment** `rbt_c`/`librbt_c.so.1` vs. **POSIX cross-compile SDK** `tools/rbt-posix-sdk` vs. **NT environment** `rbt_nt.dll`), native share-nothing SMP vs. shared-address-space `AddressSpace`/`UserThread` SMP, full ring-3 syscall ABI (`0x63` W^X `EnvMemory`, `0x64` `SYS_FUTEX`, `0x65` `SYS_THREAD_CTL` + `SWAPGS`, `0x66` `SYS_EXCEPTION_CTL` + `RbtUserExceptionFrame` + one-shot `PAGE_GUARD`), generic `SharedRuntime.fs` SMP heap gate (`initOnce`, TLS `%fs:0`/`%gs:0x30`, `rbt_heap_leave`/`reenter`, `cleaner_pop_fired`, `EnvBuf`), and pure-F# `rbt_c` SMP modules (`CSmpPal`/`CThread`/`CMmap`).
  - `user/environments/c/` & `user/libc/` ([`user/libc/build_musl_sysroot.sh`](../user/libc/build_musl_sysroot.sh), `user/libc/rbt_c.h` [staged rename from `rbt_posix.h`], [`user/libc/rbt_dl.h`](../user/libc/rbt_dl.h), [`tools/rbt-posix-sdk/README.md`](../tools/rbt-posix-sdk/README.md)): freestanding musl 1.2.5 port + capability-scoped C runtime (`vfork`/`posix_spawn` with no CoW `fork()`, scoped `VfsScope`/`Packages/1` mounts, `futex` pthreads, `ucontext_t` signals, strict-W^X `dlopen`) for native ring-3 runtimes (`.NET`, OpenJDK, BEAM, CPython, `rbt-media`). No POSIX shell or userland (`bash`, `sed`, `make`) is shipped in `rbt-os`; build systems stay in Linux/Podman `tools/rbt-posix-sdk` containers (hosted in the Linux service VM) that cross-compile native strict-W^X ring-3 ELFs targeting `rbt_c`.
- [dotnet-on-rbt.md](dotnet-on-rbt.md) — CoreCLR / NativeAOT as an ordinary ring-3 package over `UserProcess` (multi-thread shared CR3 + `futex`, dynamic page `protect` + `#PF` upcall, W^X commit), minimal capability PAL, `AssemblyLoadContext` over `Packages/1`, and capability-backed `System.Native` (`VfsScope`, `netsvc`).
- [docker-vm-and-ports.md](docker-vm-and-ports.md) — capability-scoped dedicated Linux Docker VM (`virtio-vsock` / `virtio-fs` / `BlockLease`) and 10-runtime port strategy matrix.
- [linux-compartments-and-flatpak.md](linux-compartments-and-flatpak.md) — `LinuxRun/1` Linux service VM (Podman + Flatpak), persistent/ephemeral `HvCow` compartments, read-only `Packages/1` `/nix/store` closures, and forced SSD title bars over `RWL1` `virtio-vsock`. Its Linux Manager UI is replaced by [Machines](#machines).

### Shared libraries

F# can build native libraries with the platform C ABI: SysV ELF `.so` and Win64 PE `.dll` equally. Callers need no F# runtime, but this is not automatically full .NET. Keep managed objects internal. Export scalars or opaque handles with a release function, never managed pointers.

- **Working today:** `rbtc --shared` with a heap keeps private runtime state in `.bss` per loaded module instance, not per `dlopen` handle. The first managed entry initializes it, not the first allocation. Calls are serialized and recursive entry traps. Examples, not platform limits: an [ELF host test](../user/win/winhttp/tests/native/run.sh) with a heap and [Win64 client DLLs](../user/win/build-client.sh) with `--no-heap`.
- **Design target, not guaranteed today:** our own implementations are F# throughout, even libc and GLES, including exports and bootstrap. ABI entry code is generated from F#, not handwritten C glue. This does not describe the current C, musl or ReactOS implementations.
  - **Runtime:** bootstrap needs no heap, and services initialize on demand. The heap starts on first allocation, and heap-free exports stay cheap even in mixed modules. Internal state is ordinary F# under a moving GC, with roots preserved across callbacks and reentry.
  - **Upstream reuse:** write no new C library or glue. Behind the F# ABI, link a vetted, stateless upstream leaf such as musl’s `memcmp` only after checking its full dependency closure for process or ABI state, TLS, `errno`, allocation and syscall side effects.
  - **Combined images:** optionally compile libraries together into one implementation image per environment/ABI per process. It can expose multiple logical ELF SONAMEs or PE DLLs, each keeping its export identity, including ELF symbol versions and PE ordinals. Only modules compiled together share that image's private GC.
  - **Authority:** code presence confers none. Grants remain explicit and independent of what is linked in.
- **Bulk data in one process:** borrow a stable native or arena pointer plus length. State read/write access and lifetime, normally the call only.
- **Bulk data across isolation:** use [OsChan](../os/chan.fs) with SHM or `FrozenBuf` grants, or a single-producer/single-consumer descriptor and lease protocol such as [RingLink](../os/ring_link.fs). Never send raw pointers or GC arrays. Pass a bounded, grant-relative offset and length; the receiver validates bounds and rights. Release after consumption, before reuse.
- **Copies:** produce and consume in place where possible. Not every path is zero-copy: RingLink snapshots bulk sidecars.
- [Environment library experiment](../scripts/env-library/) — isolated, opt-in proof, not a product feature or replacement. C (`rbt_c`, x64 ELF) and NT (`rbt_nt`, x64 PE) run separately. Three logical library names with distinct ABI namespaces share one canonical F# implementation image per environment per process; applications share no managed state. Checks direct and dynamic resolution, even for same-named exports, shared managed surface state, guarded fills of borrowed pixels and stale-handle rejection. On x64 Linux use Python 3, GNU binutils, MinGW x64 `as` and `dlltool`, `ld.lld`, `lld-link` and Win64 Wine (the test sets up a private prefix). Export `RBTC` as the absolute path to a mixed-heap-capable x64 compiler. From the repo root run `bash scripts/env-library/run.sh both "$(mktemp -d)"` (prefix with `xvfb-run -a` if headless).

## 6. Graphics, Compositor, Input, Audio & Media
- [home-protocol.md](home-protocol.md) — `Package` → `Profile` → `Instance` model, `AppManager/1` capability (what makes an app a Home; wrapping/attenuating/private app trees), and `DesktopHome` / recursive `MobileHome` symmetry.
- [native-apps-and-graphics.md](native-apps-and-graphics.md) — native F# apps, Home/nested desktops, recursive graphics, display vs. render grants.
- [Text input and IME](native-apps-and-graphics.md#text-input-and-ime) — focus, preedit and commit, caret-relative candidate placement, keyboard layouts, `rbt-lang` and `rbt-ime`. [Write](../user/apps/Write.fs) exercises the standard Wisp host.
- [Media worker](../user/media/Media.fs).
- [video-codec-virtiofs-and-waydroid.md](video-codec-virtiofs-and-waydroid.md) — zero-copy `Video/1` hardware codec capability (`GpuImage`, Intel ARL `iHD` / `VideoToolbox`, unifying native RBT-OS, `rbt_c` `libva`, `rbt_nt` `dxva2`, Linux VM `virtio_gpu_drv_video.so`, and Waydroid `c2.rbt.*` over `hv_vsock:5002` + DMABUF), unified HW-first + per-client `PackageRead` (role 16) SW fallback broker (`libdav1d`/`libopus`/app-private `ProRes`, 73/73 PASS), standalone zero-copy `rbt-media` (150/150 PASS), pure-F# `virtio-fs` (`0x105A` guest + jailed `vhost-user-fs`) + in-guest Dinah/`Video/1`/`Mp4Mux` recorder (zero QMP/VNC, 18/18 PASS), and live Intel i915 Waydroid `VirGL -> IR -> VirGL` 3D acceleration.

### Rendering

A window grants presentation to a surface, not control of the display. [Render](../user/render.fs) grants a separate submission lane. Clients batch commands and shader data with scoped uploads. The [direct GPU host](../user/win/direct_gpu_host.fs) executes shared-`.text` `Rbt.Gpu` (`DirectGpuContext`) per session with zero proxy workers; the [render seam](../services/graphics/gpu_render_seam.fs) enforces backend bounds. The [compositor](../services/graphics/gpu_comp.fs) can present a fenced VirGL image instead of reading the rendered target back into the client. Software presentation uses pixels.

- **Themes:** Prism, Sumi and Solstice are live on Linux. In the [native compositor](../services/graphics/gpu_comp.fs), Prism is verified; mixing themes natively is still pending verification.
- [D3D9](../user/win/d3d9/) and [D3D11](../user/win/d3d11/) use F# implementations with Win64 ABI adapters. [Differential replay](../scripts/d3d_diff/run.sh) compares software and VirGL results. A VirGL run can use a software host renderer; it does not by itself prove hardware acceleration. D3D9 [fixtures](../scripts/d3d9_pipeline.py) match their reference frames on software and on VirGL with an Intel host GPU. This is fixture parity, not full game compatibility.
- **Protocol direction:** all frontends should emit the same RGCS command stream with serialized RGIR shaders. Currently the [DXBC/D3D9 adapter](../services/graphics/DirectDxbc.fs) also accepts D3D9 shader tokens and DXBC. Translation of these API-specific formats belongs in the client library; device compilation belongs in the backend.
- [Guest scanout tests](../scripts/test_win_exec.sh) exercise the compact Windows profile on software and VirGL. They do **not** establish full NT desktop or game compatibility.
- Hardware roadmaps & testing:
  - [linux-oracle-policy.md](linux-oracle-policy.md) — oracle-exhaustion stop criteria, ban on source-grep tests, and current driver maintenance status.
  - [amd_gpu_roadmap.md](amd_gpu_roadmap.md)
  - [intel_roadmap.md](intel_roadmap.md)
  - [fake_gpu_qemu.md](fake_gpu_qemu.md)

## 7. Networking
- OS layer exposes capability-scoped transport only (`netsvc`, TCP, IPv6, UDP, DNS, NIC drivers).
- Protocol libraries (`rbt-http`, `rbt-tls`, `rbt-crypto`, `rbt-webrtc`) are standalone F# libraries kept in lockstep between Forge releases and any pinned/sibling consumers — not OS internals.
- [SSH terminal app](../user/ssh_term/SshTermApp.fs) — `rbt-term` and `rbt-ssh` over delegated TCP and monospace fonts. See [transport](../user/ssh_term/Transport.fs).
- *(Cleanup note: legacy static `os/web_*` / `os/browser_app.fs` / `rbt-tls` entries in `os/files.txt` remain to be retired once dynamic `.rbo` app loading replaces them.)*

## 8. Compatibility & Virtualization

### NT execution

Keep ReactOS's loader, RTL, object manager and handle semantics in a [ring-3 executive](../harness/nt-host/engine/). RBT controls address spaces and the grants behind external resources. A DLL adapter alone is not an isolation boundary; see [Shared libraries](#shared-libraries) for its ABI and data rules.

- **Split desktop:** the [Crysis launcher](../scripts/crysis.py) selects `--desktop` with `RBT_NT_SPLIT=1` and no trusted fallback. Calls within the application's DLLs stay local. NT and GUI service calls trap to the [syscall broker](#syscall-broker). The host gives the [executive](../harness/nt-host/engine/split_desktop.inc) the stopped thread's registers and ticket. The executive checks the request and returns the result by resuming the thread with that ticket.
- **Private GPU calls:** the [desktop D3D adapter](../user/win/d3d9/rbt_submit_desktop.c) submits command batches, not a syscall per draw. Submission and readback still trap. The [executive forwards](../harness/nt-host/engine/rbtcap.c) the ticket so RBT can check the original caller's buffers and window before returning the result.
- **Desktop request ring:** only `NtQuerySystemTime` can use the [ring entry](../harness/nt-host/engine/probe_fast.S). By default even that path uses a synchronous doorbell syscall. [Opt-in async](../harness/nt-host/engine/async_probe.sh) (`RBT_NT_ASYNC=1`) can avoid the doorbell, but the caller may still park or fall back to a direct trap. The Crysis launcher leaves async off.
- **Native PE test profile:** the separate [engine test](../scripts/test_engine.sh) can route more NTDLL services through a ring with a synchronous notification. Direct syscalls reach the same executive and handle table.
- **Desktop capability DLLs:** the [desktop test](../scripts/test_engine_windows.sh) can opt into `NT_CAPDLLS=1` for [F# `rbtcap.dll`](../user/nt/dlls/) and selected common-dialog exports. The picker enumerates existing grants, not arbitrary filesystem access.
- **NT capability services** ([sessions](../user/nt/nt_session.fs), [services](../user/nt/nt_services.fs), [VFS bridge](../user/nt/nt_vfs_bridge.fs)):
  - Scoped `VfsScope` directory bridge with strict NT path normalization (`\??\`, drive/UNC/ADS/traversal rejection).
  - 4 KiB `BlockLease` → 512-byte sector `DesktopDisk` adapter and deterministic teardown on `NtSession.retire`.
  - [pure-fsharp-nt-architecture.md](pure-fsharp-nt-architecture.md) — canonical shared-`.text` pure-F# `rbt_nt.dll` + 26 code-free PE facades ("static code is never authority"), Waves 1–3 (`859/859` + `9/9` capability denials + `76/76` FSI / `33/33` Wine 9 Wave 3), **WoW64** (`CS=0x23 <-> CS=0x33`, 136/136 PASS), pure-F# **`dxgi`/`d3d11`/DXBC** (zero LLVM, 80/80 PASS), **Win10+ Advanced** (101/101 PASS), zero-Wine/zero-ReactOS **`hostname.exe` & `PUTTY.EXE`**, **WinGet App Store** (zero `AppXSVC`, 252/252 PASS), **Microsoft Edge 159 Milestone E1 LIVE PASS** (14 pure-F# facades inside 365 MiB `msedge.dll`), and zero-ReactOS-kernel end state.
  - [nt-capability-symbiosis.md](nt-capability-symbiosis.md) — taming NT global state pollution via per-domain Object Manager namespaces, `Domain`-backed Job Objects, `\Device\RbtCap\*` virtual devices, Powerbox `VfsScope` file grants, ReactOS AMD64 PE32+ gap audit, and NT Environment Subsystem design ([`user/nt/nt_cap_bridge.fs`](../user/nt/nt_cap_bridge.fs)).
  - [blog/nt-capability-cure.md](blog/nt-capability-cure.md) — blog post foundation: *"Curing NT's Capability Model (Without Rewriting Windows Apps)"* — ring-3 ReactOS executive, two-level Model A/B cure, System Linux vs. System NT symmetry, Environment Subsystems, empirical gap check, and demo beats.
  - [win32-reactivity.md](win32-reactivity.md) — Win32 UI / reactivity design notes.

### Virtual machines

- **[Hypervisor](../os/HYPERVISOR.md)** ([`os/vmx.fs`](../os/vmx.fs), [virtualization services](../services/virtualization/)): authority boundary, management protocol, Linux sessions, virtual devices, copy-on-write disks, test commands and known gaps.

### Machines

[Machines](../user/apps/Machines.fs) is a standalone Wisp app that replaces Linux Manager. It lists only the Linux, NT and VM [providers](../user/machines/) delegated to it, and works through opaque handles rather than grants.

- **Home pins:** a [pin](../user/machines/MachinePins.fs) opens one entry of one machine generation. It is launch-only and carries no management authority. Resetting or deleting the machine invalidates it.
- **NT machines:** each installed app has its own private storage and window. Sharing one NT environment between apps is disabled.
- **Tests:** [app model](../scripts/test_machines_app.fsx) and [desktop acceptance](../scripts/test_machines.sh).

## 9. Runtime, Compiler & Hardware Foundations
- [BOOTSTRAP.md](BOOTSTRAP.md) — build graph, pinned toolchain, and bootstrap flow.
- [arm64-bringup.md](arm64-bringup.md) — dual-image ARM64 Apple M1 HVF bringup (verified 256 MiB / 2 vCPU and 384 MiB / 4 vCPU) and bare-metal HAL roadmap (Apple Silicon 16 KiB / AIC+FIQ / DART, Snapdragon GICv3 / ACPI / SMMUv3, small SoCs).
- [x86-gc.md](x86-gc.md) — x86-64 moving GC layout and safepoint design.
- [globals-design.md](globals-design.md) — per-process state and eliminating ambient globals.
- [dispatch_dump_format.md](dispatch_dump_format.md) — scheduler/dispatch dump format.
- [review-notes.md](review-notes.md) — review notes and architectural invariants.
- [handoff/](handoff/) — historical track handoff notes.

## 10. Usage & Developer Guides

- **VST desktop:** [`scripts/storage/vst.sh`](../scripts/storage/vst.sh) starts the VM if needed and opens its desktop; `--help` lists the other commands.
- **Browser access:** `scripts/storage/vst.sh web PRIVATE_IPV4` temporarily serves the desktop at `http://PRIVATE_IPV4:8787/`. Use VST's own LAN or WireGuard address. There is **no login**: anyone who can reach the address can control the VM. Ctrl-C stops sharing, not the VM.

### Planned
- Building `BOOTX64.EFI` and running live QEMU/KVM tests (local & `vst`).
- Writing and publishing a native `.rbo` F# app and multi-library bundle.
- Provisioning Home catalogs, `BlockPool` volumes, `VfsScope` grants, and `Packages/1` closures.
- Porting and packaging a foreign runtime / language package manager inside `UserProcess`.
- Debugging faults, GC pauses, IPC/capability denials, and GPU/network traces.
