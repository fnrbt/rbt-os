# Capability-Scoped Linux Docker VM & Native-vs-VM Port Matrix

Engineering design for running Linux OCI/Docker workloads inside a dedicated, capability-scoped guest VM over `rbt-os`'s existing hypervisor stack ([`services/virtualization/hv_vmm.fs`](../services/virtualization/hv_vmm.fs), [`services/virtualization/hv_virtio.fs`](../services/virtualization/hv_virtio.fs), [`services/virtualization/hv_cow.fs`](../services/virtualization/hv_cow.fs), [`services/virtualization/hv_block.fs`](../services/virtualization/hv_block.fs)), plus the ranked native-vs-VM port matrix and Dinah's cross-heap GC isolation design.

---

## 1. Docker VM Architecture

Rather than adding a Linux syscall compatibility layer to ring-0 or handing apps an ambient Docker daemon socket, `rbt-os` isolates OCI containers in **one dedicated Linux guest VM** composed by Home / [`HvCompose`](../services/virtualization/hv_compose.fs). Every boundary between host capabilities and the Linux guest is an explicit, revocable virtio or `CapRpc` grant.

```mermaid
flowchart LR
    subgraph Host["rbt-os Host (Capability-Scoped Services)"]
        Home["Home / HvCompose\n(policy & revocation)"]
        DockerCap["Docker/1 CapRpc\n(image & container policy)"]
        Vfs["VfsScope.Grant\n(narrowed bind mounts,\nquotas, RO/RW)"]
        Cow["HvCow + BlockLease\n(RO base OCI layers +\nwritable overlay / PGDATA)"]
        Net["NdForward / PortCap/1\n(explicit TCP port grant)"]
        App["Native F# rbt-postgres\nor .NET NativeAOT EF Core"]
    end

    subgraph Guest["Dedicated Linux Docker VM (hv_vmm.fs)"]
        Dockerd["dockerd / podman\nvsock://2:2375"]
        PG["PostgreSQL Container\n(TCP 5432, PGDATA)"]
    end

    Home --> DockerCap
    Home --> Vfs
    Home --> Cow
    Home --> Net
    DockerCap <-->|"virtio-vsock (dev 19)\nGuestDmaView-fenced"| Dockerd
    Vfs <-->|"virtio-fs (dev 26)\nFUSE -> VfsScope ops"| PG
    Cow <-->|"virtio-blk (dev 2)\nHvDiskGrant"| PG
    Net <-->|"virtio-net (dev 1)\nNdForwardGuest"| PG
    App -->|"Postgres/1 -> PortCap/1\n(only TCP 5432, no Docker cap)"| Net
```

### 1.1 Existing Hypervisor Foundation

All four core VM pillars already exist in `rbt-os`:

| Component | Existing File | Key Mechanisms Reused |
|---|---|---|
| Per-guest VMM | [`services/virtualization/hv_vmm.fs`](../services/virtualization/hv_vmm.fs) | One ring-0 proc per guest, 2 MiB NPT/EPT RAM chunks, x2APIC/IOAPIC/MP-table, KVM clock MSRs, exit loop, `VM_PCI_PROFILE` support |
| Split-ring virtio | [`services/virtualization/hv_virtio.fs`](../services/virtualization/hv_virtio.fs) | One backend worker proc per device over SPSC rings; DMA fenced by `GuestDmaView` (`bqEnter` / `bqLeave` / `viommuDmaPage`); `VIRTIO_F_VERSION_1` |
| COW layer disk | [`services/virtualization/hv_cow.fs`](../services/virtualization/hv_cow.fs), [`services/virtualization/hv_block.fs`](../services/virtualization/hv_block.fs) | 8-sector (4 KiB) cluster copy-on-write overlay (`Cow.openView`, `Cow.rollback`), read-only base slice, atomic generation-sector rollback, `HvDiskGrant` (`CowView`) |
| Scoped host caps | [`services/storage/vfs_scope.fs`](../services/storage/vfs_scope.fs), [`services/storage/block_lease.fs`](../services/storage/block_lease.fs), [`services/network/netsvc.fs`](../services/network/netsvc.fs), [`os/cap_rpc.fs`](../os/cap_rpc.fs) | `VfsScope.narrow` / `revoke`, `BlockLease.OwnerGrant` / `SessionGrant`, `NdForward` / `NdForwardGuest`, `CapRpc` object routing |

**Slot layout note:** `services/virtualization/hv_virtio.fs` currently defines `VIRTIO_NSLOTS = 8` for MMIO virtio devices (`virtio-console` dev 3, `virtio-blk` dev 2, `virtio-net` dev 1, `virtio-gpu` dev 16, `virtio-input` dev 18, `virtio-sound`, `virtio-iommu` dev 23). Adding `virtio-vsock` (dev 19) and `virtio-fs` (dev 26) requires either attaching them via the existing PCI profile (`services/virtualization/hv_vpci.fs`, `services/virtualization/hv_pci.fs`) or expanding `VIRTIO_NSLOTS` from `8` to `12`.

### 1.2 `virtio-vsock` Docker/Podman API Bridge -> `CapRpc` (`Docker/1`)

- Inside the VM, `dockerd` (or rootless `podman`) binds **only** to `vsock://2:2375` — never to a guest TCP port or ambient host socket.
- A dedicated host worker proc (`hvVsockProc`, mirroring `hvConProc` and `hvBlkDevProc` in [`services/virtualization/hv_virtio.fs`](../services/virtualization/hv_virtio.fs)) owns the split virtqueues (`rx`, `tx`, `event`) behind `GuestDmaView` DMA translation checks.
- The worker exposes a framed host-side `CapRpc` service (`Docker/1`) rather than forwarding raw arbitrary HTTP paths to untrusted apps:
  - `run` — validated against an explicit launch policy (allowed image digests, memory/CPU ceiling, approved `VfsScope` mount aliases, approved port list).
  - `stop` / `inspect` / `ps` / `logs` — scoped strictly to containers minted under the caller's `Docker/1` child capability (a caller cannot list or stop sibling tenants' containers).
  - `portForward` — asks the composer to mint an explicit `PortCap/1` token for a single container port; containers cannot open arbitrary host listeners.
- **No ambient root-equivalent socket:** arbitrary `--privileged`, host-PID, host-network, and unapproved bind-mount flags are rejected by construction in the host `CapRpc` adapter before any JSON crosses `virtio-vsock`.

### 1.3 `virtio-fs` Scoped to Explicit `VfsScope.Grant` Bind Mounts

- Each container bind mount is registered with the composer as a named `virtio-fs` tag backed by a single [`VfsScope.Grant`](../services/storage/vfs_scope.fs) (typically narrowed via `VfsScope.narrow` to a subdirectory, RO/RW `Rights`, `ByteQuota`, and `EntryQuota`).
- A host worker proc (`hvFsProc`) translates guest FUSE requests (`LOOKUP`, `GETATTR`, `OPEN`, `READ`, `WRITE`, `CREATE`, `MKDIR`, `UNLINK`, `READDIR`, `STATFS`) directly onto `VfsScope.stat`, `list`, `read`, `write`, `mkdir`, and `delete`.
- Security properties inherited automatically from `services/storage/vfs_scope.fs`:
  - **Zero ambient host paths:** the guest sees only its granted mount tag; `..` traversal and symlink escapes cannot cross the lease root.
  - **Path validation & quotas:** `maxSegmentLen = 56`, `maxPathDepth = 32`, and hierarchical byte/entry quotas enforced across the lease chain.
  - **Instant revocation:** calling `VfsScope.revoke` on the host immediately fails subsequent guest FUSE operations with `EACCES` / `ESTALE` without needing guest cooperation.

### 1.4 `BlockLease` + `HvCow` OCI Layer Volume

Storage inside the Docker VM is deliberately split into **two separate block devices**:

1. **OCI rootfs / container layer volume (`/dev/vda`) — `HvCow` (`CowView`)**
   - Immutable pulled base image layers reside on a read-only `BdevPartition` base slice (`Cow` magic `0x42435346` / `0x31455341`).
   - Writable ephemeral container state lives in a disjoint overlay partition (`0x43435346` / `0x3130574F`).
   - `HvDiskGrant` enforces single-owner write isolation and atomic generation-sector rollback (`Cow.rollback`) to wipe corrupted container state cleanly.
   - **Current limit to address in implementation:** `Cow.MaxSectors` in [`services/virtualization/hv_cow.fs`](../services/virtualization/hv_cow.fs#L14) is currently `1048576L` (512 MiB, <= 512 KiB RAM index). For multi-gigabyte OCI images, either raise the cluster size (e.g., 64 KiB clusters for a 4 GiB+ overlay with the same RAM index footprint) or back the writable overlay with a [`BlockLease`](../services/storage/block_lease.fs) volume pool.
2. **Durable application data volume (`/dev/vdb`, e.g., `PGDATA`) — `BlockLease.SessionGrant`**
   - Mounted separately from the OCI overlay so updating or rolling back a container image **never** rolls back or discards committed database WAL/data pages.
   - Home retains `BlockLease.OwnerGrant` and delegates only a revocable `SessionGrant` (with explicit block quota and flush semantics) to the VM's `hvBlkDevProc`.

### 1.5 Explicit Port-Forward Capabilities (`PortCap/1` over `NdForward`)

- [`services/network/netdev.fs`](../services/network/netdev.fs) and [`services/network/netsvc.fs`](../services/network/netsvc.fs) already model guest forwarding explicitly via `NdForward = { Address: int; Port: int; Dns: int }` and `NdForwardGuest`.
- We extend this pattern with **per-port capability grants (`PortCap/1`)**:
  - A container listens on its private guest virtual IP (no host `0.0.0.0` binding, no wildcard NAT table).
  - The composer mints a `PortCap/1` binding `{ vmId; guestPort; proto = TCP; peerAllow }` and delivers it only to authorized client processes inside their `CapRpc` `Environment/1`.
  - Optional future fast path: direct `virtio-vsock` stream relay inside `PortCap/1` so DB traffic never even transits Ethernet/IP framing.
  - Revoking `PortCap/1` tears down active flows immediately in `netsvc`.

---

## 2. Walkthrough: PostgreSQL in the Docker VM -> Native F# `rbt-postgres` / `.NET` EF Core

1. **Provisioning (Home / `HvCompose`):**
   - Pulls pinned `postgres:17` OCI base image into read-only base slice; allocates fresh `CowView` overlay for `/dev/vda`.
   - Allocates or re-attaches a durable `BlockLease` volume (`PGDATA`, e.g., 4 GiB quota) as `/dev/vdb`.
   - Mints a **read-only** narrowed `VfsScope.Grant` containing `initdb.d/`, `pg_hba.conf`, and TLS server cert/key, mounted via `virtio-fs` tag `pg-config`.
   - Leaves outbound guest internet egress **disabled** (`Dns = 0`, no uplink route).
2. **Container Launch (`Docker/1` over `virtio-vsock`):**
   - Host orchestrator calls `docker.run` with pinned digest, `/dev/vdb` attached at `/var/lib/postgresql/data`, `pg-config` read-only mount, memory cap (e.g., 512 MiB), and requested exposed port `5432/tcp`.
   - PostgreSQL starts with SCRAM-SHA-256 + TLS enabled and binds `5432/tcp` inside the guest.
3. **Capability Delegation to Native Client:**
   - Composer calls `docker.portForward` for `(containerId, 5432, TCP)` and wraps the resulting `PortCap/1` plus a read-only secret grant (connection credentials) into an attenuated `Postgres/1` capability inside the client app's `Environment/1`.
   - A native F# `rbt-postgres` app (or `.NET` NativeAOT app using EF Core + `Npgsql` inside `UserProcess`, per [`docs/dotnet-on-rbt.md`](dotnet-on-rbt.md)) resolves `"db"` from its `Environment/1` and connects over the scoped TCP `5432` stream (with zero access to `Docker/1`, `BlockLease.OwnerGrant`, `VfsScope`, or arbitrary LAN/internet hosts).
4. **Upgrade, Revocation & Recovery:**
   - **Revoke one app:** drop its `PortCap/1` grant; active TCP flows terminate immediately while PostgreSQL keeps running for other authorized apps.
   - **Upgrade image:** stop container, swap read-only base slice to `postgres:17.x`, run `Cow.rollback` on `/dev/vda` overlay, reattach untouched durable `BlockLease` `PGDATA` on `/dev/vdb`.
   - **Hard VM crash:** `hv_vmm.fs` reaps the guest and its device worker procs cleanly; `BlockLease` flushes and `PGDATA` recovers via PostgreSQL's own WAL replay.

### Security & Failure-Mode Summary

| Threat / Failure | Mitigation |
|---|---|
| Ambient Docker socket escape | `dockerd` listens only on `vsock://2:2375`; apps never receive raw socket or `--privileged` verbs |
| Container bind-mount traversal | `virtio-fs` routes strictly through `VfsScope.Grant` (path validation + quotas + instant revoke) |
| Runaway container fills host disk | Per-VM `HvCow` overlay size + `BlockLease` quota cap; host OS partitions are unmapped |
| Image rollback wipes database | Ephemeral OCI rootfs (`/dev/vda`, `HvCow`) strictly separated from durable `PGDATA` (`/dev/vdb`, `BlockLease`) |
| Compromised DB scans host LAN | Guest egress disabled by default; only explicitly minted `PortCap/1` endpoints are reachable |
| Guest DMA attacks host RAM | Every virtqueue buffer checked through `GuestDmaView` / `viommuDmaPage` in `hv_virtio.fs` |

---

## 3. Ranked Native-vs-VM Port Matrix

Ranked from **lowest friction / strongest native capability fit** to **highest friction / VM-first**:

| Rank | Workload / Runtime | Recommended Target | Execution Model & Existing Primitives | W^X Posture | Key Gap / Risk |
|---:|---|---|---|---|---|
| 1 | **WASI-P2 (WebAssembly components)** | **Native** | `UserProcess` + existing `user/boxes/` Wasm memory model + `CapRpc` host imports | Static `CodeRx` (AOT) or `DualCodeWx` -> `sealRegionRx` | Component-model WIT -> `CapRpc` adapter generation |
| 2 | **Dinah Shell** | **Native (done)** | Ring-3 `dinah.elf` + [`user/dinah/cap_shell.dinah`](../user/dinah/cap_shell.dinah) + [`os/dinah_shell.fs`](../os/dinah_shell.fs) | `mprotect` seal `RW` -> `RX` (`user/components/foreign_app.fs`) | Wiring `DinahShell` flags into `foreign_app.fs` in Wave 3 |
| 3 | **Erlang / BEAM interpreter** | **Native** | `UserProcess` (`spawnThread` + `futex` for schedulers), `VfsScope`, `netsvc` | Pure `CodeRx` interpreter (or dual-mapped JIT later) | Freestanding `user/libc` POSIX timer/poll subset |
| 4 | **Native NT symbiosis** | **Native (in progress)** | Existing `os/nt_vfs_bridge.fs` + `UserProcess` multi-page PE loader | Static `CodeRx` + guarded page tables | Completing Win32 subsystem API surface |
| 5 | **`.NET` NativeAOT** | **Native** | `UserProcess` Phase 1 (`spawnThread`, `futex`, `NoAccess`/`ReadOnly` guard pages, `#PF` upcall, `Packages/1` — see [`docs/dotnet-on-rbt.md`](dotnet-on-rbt.md)) | Static `CodeRx` only (no RyuJIT required) | Freestanding `libc++` / `System.Native` PAL completion |
| 6 | **Go** | **Native** | `UserProcess` (`spawnThread` + `futex` + `%fs` TLS + `NoAccess` stack guards + `#PF` upcall) | Static `CodeRx` | Thin `rbt-os` `GOOS` runtime port replacing Linux syscalls |
| 7 | **JVM / Graal Native Image** | **Hybrid** | **Graal Native Image:** Native `UserProcess` Phase 1. **HotSpot JIT:** Phase 2 (`allocDualRegion` + `writeDualCode` + `sealRegionRx`) or Docker VM | Native Image = pure `CodeRx`; HotSpot = dual-mapped W^X | HotSpot assumes `mmap`/`RWX`/signal-heavy safepoints |
| 8 | **Python (CPython)** | **Hybrid** | **Pure Python + stdlib:** Native `UserProcess` via `user/libc` + `VfsScope`. **C-extension/ML wheel ecosystems:** Docker VM | Pure `CodeRx` interpreter | Heavy native `.so` ecosystems (`numpy`, `torch`) assume glibc/Linux |
| 9 | **Stock C PostgreSQL** | **VM first** | Dedicated Docker VM (`PGDATA` on `BlockLease`, `PortCap/1` for TCP 5432); native port long-term only | Unmodified upstream Linux binary inside VM | Upstream heavily uses `fork()`, SysV SHM, POSIX signals, and `fsync` semantics |
| 10 | **Docker / OCI workloads** | **VM (permanent)** | Dedicated capability-scoped Linux VM (`virtio-vsock`, `virtio-fs`, `HvCow`, `NdForward`) | Full Linux kernel isolation via NPT/EPT | Bump `VIRTIO_NSLOTS` / use PCI profile; implement `hvVsockProc` + `hvFsProc` |

---

## 4. How Dinah's Shape-Cached `CapRpc` Avoids Cross-Heap GC Cycles

In traditional two-runtime embeddings (e.g., a dynamic scripting heap holding direct pointers to F# GC objects whose closures capture pointers back into the scripting heap), neither collector can trace across the boundary, producing uncollectable cross-heap reference cycles or use-after-free crashes.

[`user/dinah/cap_shell.dinah`](../user/dinah/cap_shell.dinah) + [`os/dinah_shell.fs`](../os/dinah_shell.fs) eliminate cross-heap GC cycles **by construction**:

1. **Integer-only boundary (zero cross-heap pointers):** Dinah proxies wrap only a monotonic 63-bit integer ticket (`int64`) inside a `shape(...)` object. The host F# heap never stores a pointer into Dinah's heap, and Dinah never sees a host address or `FrozenBuf` handle.
2. **Metadata-only shape caching:** `endpoint()` snapshots only the interface spelling and method signatures (`{method, input, output}`) into `interfaces[key]`. It **never** caches a live receiver ticket, so releasing the original object frees its slot cleanly while future instances still reuse the compiled hidden-class slots with zero re-negotiation.
3. **Immutable staged value transfer for `>64B` payloads:** Large `Text` (`<=4 KiB`) and `Bytes` (`<=64 KiB`) cross the existing 64-byte `native/rbt-os.dinah` scratch window in chunks into a host-owned staging buffer (`FrozenBuf` in kernel mode). There are no shared mutable buffers or pinned Dinah arrays during blocking RPCs.
4. **Connection-local strong roots with monotonic non-reused IDs:** The host stores live exports in a bounded `imports[64]`/`tickets[64]` table. Releasing a handle drops the host slot immediately and never reuses its ticket ID, so stale Dinah references deterministically return `errClosed` (`1`) instead of aliasing a new object.
5. **Lexical scope hygiene & bulk teardown:** `using(cap, fn)` and `withScope(fn)` (built on Dinah's `defer`) release every acquired ticket deterministically in LIFO order even when exceptions unwind. If the Dinah guest crashes or disconnects anyway, `DropAll()` / `CapRpc.serve` exit drops all 64 export slots in one pass.
6. **Bounded promise pipeline (`maxPending = 7`):** Pipelined calls (`env.resolve("packages").count()`) store temporary intermediate capabilities strictly in the provider's fixed 7-slot `answers[]` array and clear every slot atomically on `opFinish` or `opCancel` — zero lingering promise graphs survive a batch.
