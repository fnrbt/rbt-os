# Trusted Code, Capability Tables, and Format-Blind Loading

Design note covering how `rbt-os` separates ring-0 **managed processes** from ring-3 **user processes**, gates ring-0 execution with unforgeable kernel capability tags (without code signing or PKI), re-mints trusted code handles across reboots, and shares verified allocation-free `.rbo` library routines across the heap boundary.

## 1. Two Coequal Process Models

- **Managed processes (ring 0):** code emitted by `rbt-compiler` with language-level isolation (no raw memory/MMIO primitives, enforced GC safepoints, independent per-process moving GC heap). **Strict W^X by design:** `rbtc` + `DynRbo` guarantee ring-0 code is never writable and executable simultaneously. Communicates strictly through kernel IPC and `CapRpc`, holding zero ambient authority.
- **User processes (ring 3):** hardware-isolated `UserProcess` instances ([`os/user_process.fs`](../os/user_process.fs)) with separate `CR3` address spaces, strict W^X segments (`CodeRx`, `DualCodeWx`, `PrivateRwNx`, `LazyRwNx`), hierarchical `Domain` budgets, revocable `AdoptCap` reparenting, and atomic `handover`. Used for native C/musl (`rbt_c`), `.NET`, NT/Win32 (`rbt_nt`), and untrusted/JIT workloads (such as the browser document VM): **ring-3 private userland memory is capability-sandboxed** within its `UserProcess.Domain` and can never touch ring-0 or ambient OS authority.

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
- **Relocation tables -> PIC + data-side GOT/IAT:** legacy `rbt-compiler` `.rbo` loading linked via relocation/patching tables (`ManagedLink` / `os/rbo.fs`); the unified target across ELF, PE, and `.rbo` replaces code-page patching with pure PIC + data-side GOT/IAT indirection (see [Section 7](#7-unified-pic-and-data-side-gotiat-model-across-elf-pe-and-rbo)).
- **Cross-heap boundary & `NoAllocSysV` (`RBTAOTM1` v3):** ordinary `.rbo` functions assume the `rbt-compiler` GC heap layout (shared by ring-0 managed processes and the unified-heap browser, unsafe for foreign ring-3 heaps). Functions verified by `rbt-compiler` as allocation-free carry `symbolFlagNoAllocSysV = 0x02` (or `symbolFlagNoAllocSysVHelper = 0x04`). `Rbo.linkForeignNoAllocSysV` extracts strictly the verified allocation-free transitive closure (e.g. `Rbt.Stdlib.rbo` math routines) so ring-3 user processes call pure library code directly without syscall trampolines.

---

## 6. Pushing the Capability Model Deep into the OS Itself

Most capability-inspired systems sandbox untrusted apps at the outer process perimeter while leaving the OS kernel, hardware drivers, compatibility libraries, and hypervisor internals built around ambient global authority. `rbt-os` pushes the capability model **all the way inside the OS itself** across four interlocking layers:

1. **Static code is never authority:** executable `.text` pages are inert, immutable, and shared globally across processes — one canonical `rbt_nt.dll` + 26 code-free PE facades for NT ([pure-fsharp-nt-architecture.md](pure-fsharp-nt-architecture.md)), one `librbt_c.so.1` + ELF facades for the C environment ([smp-and-shared-heap-environments.md](smp-and-shared-heap-environments.md)), and pure-PIC `.rbo` modules for native actors. Presence of a library or export grants zero ambient authority; explicit runtime capability handles enforce 100% of access checks fail-closed.
2. **Internal OS drivers as capability-attenuated `.rbo` actors:** hardware drivers are no longer statically baked into `BOOTX64.EFI` with unrestricted ring-0 `Raw.*` / physical memory access. Instead, `os/driver_loader.fs` fetches matched driver `.rbo` modules strictly via storage-agnostic **`PackageRead` (role 16)** — enabling parent->child scoped driver injection in recursive RBT-OS instances — and mints a per-BDF `DeviceCapGrant` conferring **only** that device's declared PCI BAR window, IRQ vector budget (with interrupt remapping), and IOMMU-bounded DMA page quota.
3. **Domain-budgeted memory & cleaner-owned resources:** physical memory and process budgets carve strictly down the `Launch.Root` / `UserProcess.Domain` / `EnvMemory` tree (zero global ambient allocators), keeping a clean separation between **ring-0 W^X by design (`rbtc`)** and **ring-3 capability-sandboxed private userland memory**. Bulk off-heap buffers and shared regions (`SharedRegion` in kernel IPC and `EnvBuf` in `rbt_c` / `rbt_nt`) are owned by ref-counted handles tied to GC cleaners (`cleaner_add` / `cleaner_pop_fired`), eliminating error-prone manual multi-bail-point free paths across both the OS and user environments. Developer storage extends the same `Launch.Root` lifetime model to immutable `PackageRead` CAS, snapshottable `Workspace` volumes, and `O(1)`-reclaimed `BuildArena` scratch storage ([dev-environment-and-toolchains.md](dev-environment-and-toolchains.md)).
4. **Capability-enforced environment & VM seams:** neither compatibility environments nor guest VMs receive ambient host reach:
   - NT & C environments fail closed on ungranted network, filesystem, audio capture, display capture, TLS root, registry persistence, global hook, and clipboard calls (verified 9/9 on canonical `rbt_nt.dll`).
   - Hypervisor `hv_vsock` enforces a fail-closed port allowlist (`OP_RST` when a VM lacks a capability grant such as `VideoCapabilityGrant` on port `5002`), `hv_gpu` validates per-VM resource ownership before binding zero-copy `Video/1` DMABUF surfaces, and `virtio-fs` (`Vfs/1` + jailed `vhost-user-fs`) confines host directory access to one canonical root with symlink-escape rejection ([video-codec-virtiofs-and-waydroid.md](video-codec-virtiofs-and-waydroid.md)).

---

## 7. Unified PIC and Data-Side GOT/IAT Model Across ELF, PE, and `.rbo`

To share physical `.text` pages across every process and enforce strict-from-birth W^X (a code page is **never** writable at load time, even momentarily), `rbt-os` converges all executable formats onto one relocation discipline: **position-independent `.text` (PIC) paired with private data-side indirection tables**:

| Format | Code (`.text`, shared RX) | Data-Side Indirection (private RW / RELRO) | Current Status |
| --- | --- | --- | --- |
| **ELF `.so` (`librbt_c.so.1`)** | Pure RIP-relative PIC `.text`, zero text relocations | ELF `.got` / `.got.plt` per-process data pages | **Built & verified** |
| **Win64 PE `.dll` (`rbt_nt.dll` + 26 facades)** | Canonical shared `.text`/`.rdata`; facades contain zero `.text` | Per-process IAT / data-section slots + `rbt_bind_heap` | **Built & verified** |
| **Browser Document VM (`BLV4SNAP` v14+)** | Immutable read-only shared code image (`0` post-load code patches) | Fixed data-side `ImportSlots` (`0x530000400000`) + `FuncTable` | **Built & verified** |
| **Native `.rbo` modules (Pure-PIC v4)** | Pure-PIC `.text` with **0 `.text` relocations / 0 `.text` patches**, shared immutable `R-X` `.text` + `R--` `.rodata` | Per-instance private `.got` sealed `R--` (**RELRO**) before execution + per-heap `FuncTable` / literal slots | **Built & verified (staging — 54/54 PASS)** |

**Verified invariant (`rbo-pic-got`, 54/54 PASS):** Pure-PIC v4 `.rbo` modules load cleanly with **0 `.text` patches**, independent per-instance RELRO `.got` pages, and verified shared physical `.text` mapped **8 GiB apart** — unifying every executable format on `rbt-os` (kernel driver, native app, C shared library, Win64 DLL, and browser snapshot) onto strict-from-birth W^X with zero per-instance code copies. *(Legacy v1..v3 non-PIC `.rbo` support remains in `os/dyn_rbo.fs` during migration.)*

---

## 8. Minimal `BOOTX64.EFI` Boot Boundary and Loadable `.rbo` Hardware Drivers

### Shrinking `BOOTX64.EFI` from Monolith to Micro-Bootstrap
An audit of the baseline desktop image (`os/files_desktop.txt`, 603 `.fs` files) measured `BOOTX64.EFI` at **63.03 MiB** (`66,095,616` bytes): `33.0 MiB` `.text` (kernel + 73 hardware drivers + hypervisor + desktop apps), `14.5 MiB` statically embedded `native-ime` lexicons, `8.7 MiB` `__gctable`, and `5.7 MiB` UI font raster assets — with all 15 `ACTORS` statically linked into the boot image.

The modularization boundary keeps **only** the minimal bootstrap core inside `BOOTX64.EFI` (target **~2–4 MiB**):
- Micro-kernel (`os/` memory, scheduler, IPC, `CapRpc`, PCI enumeration, IOMMU `vtd`/`amdvi`, `device_grant`/`device_port`, VirtIO bus transport)
- Minimal boot storage & CoW package store reader
- Cryptographic hash/signature verifier (`SHA-256` / Ed25519)
- `os/dyn_rbo.fs` (`DynRbo` isolated-heap W^X loader) and `os/driver_loader.fs`

Everything else — hardware drivers, hypervisor/VMM, storage/graphics/network services, IME lexicons, and desktop apps — moves out of `BOOTX64.EFI` into signed, content-addressed `.rbo` modules loaded strictly on demand.

### Storage-Agnostic Driver Fetch via `PackageRead` (Role 16)
`os/driver_loader.fs` never reads a hardcoded disk path or ambient ESP directory directly. It fetches driver `.rbo` artifacts strictly through a **`PackageRead` (role 16)** capability (`lib/protocols/PackageRead.protocol.fs`):

- **Bare-metal / root OS:** binds `PackageRead` to the local CoW package store (or boot ESP package partition).
- **Recursive child RBT-OS instance:** receives a **monotonically attenuated `PackageRead` (role 16)** lane from its parent OS. The parent chooses the exact subset of driver `.rbo` packages visible to the child; requesting any package outside the granted scope fails closed (`Err ScopeDenied`).
- **Declarative PCI matching & scoped `DeviceCapGrant`:**
  1. `os/driver_loader.fs` matches discovered PCI `(vendor, device, classCode, classMask)` tuples against a declarative `DriverMatchRule[]` allowlist.
  2. For each match, `loadDriverFromPackageRead` fetches the `.rbo` via role 16, verifies its Ed25519 signature, SHA-256 digest, and `RBTAOTM1` header, and loads it via `DynRbo.loadTrustedModule`.
  3. The driver receives a `DeviceCapGrant` bound to **one** PCI BDF with explicit `BarGrant` bounds/writability, `IrqGrant` vector cap + interrupt-remapping check, `DmaGrant` page quota + IOMMU check, and a revocation epoch. Cross-device BAR/IRQ requests, out-of-bounds/unaligned MMIO, read-only BAR writes, DMA quota overruns, and revoked grants fail closed.
  4. Driver `.rbo` actors compile **without `os/rbt_prelude.fs`** (zero `Raw.*` intrinsics), communicating hardware actions strictly through the typed `DriverDevice` broker.

### Modularization Status
- **Built & verified (Phase 1, staged in `loadable-drivers` — 81/81 PASS):**
  - `os/driver_loader.fs`: declarative PCI matching, per-BDF `DeviceCapGrant` enforcement, **`RPK1` driver packages** (`rbt-driver-*-1.0.0.rpk1`), signed **`OsGeneration` driver closure** verification, and zero-copy **`PackageRead` (role 16)** provider with monotonic parent->child attenuation and immediate revocation cascade (`test_driver_loader.fsx`, **81/81 PASS**).
  - `LOADABLE_DRIVERS` target class in `tools/build/b` emitting **5 standalone loadable `.rbo` hardware drivers** (packaged as `RPK1`) outside `BOOTX64.EFI`:
    - `driver-virtio-fs.rbo` (74,729 B — PCI `0x1AF4:0x105A`)
    - `driver-rtw89.rbo` (30,646 B — Realtek RTL8852AE Wi-Fi 6, PCI `0x10EC:0x8852`)
    - `driver-sdhci.rbo` (8,774 B — PCI SDHCI class `0x080500/01`)
    - `driver-amd-vega.rbo` (3,795 B — AMD Vega, PCI `0x1002:0x15DD/0x15D8`)
    - `driver-amd-navi22.rbo` (3,265 B — AMD Navi 22, PCI `0x1002:0x73DF`)
- **Planned (Phase 2+):** extracting the remaining hardware drivers (Intel GPU, Wi-Fi/Eth NICs, xHCI USB, ACPI, HDA, NVMe/AHCI, VirtIO-GPU/Vsock), moving the 15 static `ACTORS` (especially 14.5 MiB `native-ime`) and UI font packs to `PackageRead` assets, and cutting `BOOTX64.EFI` down to the ~2–4 MiB micro-bootstrap core.
