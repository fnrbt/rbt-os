# .NET on `rbt-os`

Design note for running `.NET` (NativeAOT and CoreCLR) as an ordinary, untrusted ring-3 package over [`os/um_sandbox.fs`](../os/um_sandbox.fs).

## Principles

- **Zero `.NET`-specific code in the OS kernel:** the kernel exposes only format-agnostic memory, thread, fault-delivery, and capability primitives. No CLR types, assembly loaders, or runtime assumptions enter ring-0.
- **Untrusted artifact provenance:** unlike `rbt-compiler`-attested `TrustedManagedRbo` packages, `.NET` runtimes, IL assemblies, NativeAOT binaries, and RyuJIT outputs are `UntrustedArtifact`s confined to ring-3 `UmSandbox` with explicit capability grants and revocable hierarchical `Domain` budgets.
- **Strict W^X & no ambient authority:** no `RWX` page protection exists. Every file, network, clock, and package operation is mediated by an explicit capability (`VfsScope`, `netsvc`, `Packages/1`).

## Generic Ring-3 Primitives (`os/um_sandbox.fs`)

Three generic primitives support `.NET` as well as multi-threaded C++ and Wasm workers:

1. **Multi-thread shared CR3 & `futex` wait/wake**
   - `Domain` tracks `MaxThreads` and `UsedThreads` (`createRootWithThreads`, `deriveWithThreads`; `createRoot`/`derive` default to `max 1 (maxSandboxes * 8)`, capped to parent's remaining budget on `derive`).
   - `spawnThread` / `exitThread` create and retire `SandboxThread`s sharing the sandbox's address space (`CR3`), enforcing executable entry and 16-byte-aligned writable stack validation.
   - `futexWait` / `futexWake` park and wake threads on 4-byte-aligned readable guest words.
   - `kill`, `revokeDomain`, `reparentSandbox`, `reparentDomain`, and `handover` deterministically reap killed threads and conserve `UsedThreads`.
2. **Dynamic page protection & `#PF` fault upcall**
   - `PagePerm` = `NoAccess | ReadOnly | ReadWrite | ExecRead` (strictly no `RWX`).
   - `protectPages` validates page-aligned mapped ranges atomically, rejects `CodeRx` → `ReadWrite` and `DualCodeWx` → `ReadWrite` upgrades, and updates leaf PTE flags via `umLeafSlot` (`0x400L` reserved non-present bit for `NoAccess`, `umNx ||| 5L` for `ReadOnly`, `umNx ||| 7L` for `ReadWrite`, `5L` for `ExecRead`). Non-host teardown frees `NoAccess` frames explicitly before `umFreeUserTable` so guard pages cannot leak.
   - `registerFaultUpcall` / `completeFaultUpcall` / `simulateFaultDelivery` route `#PF` faults to a registered executable ring-3 handler with an `InFaultUpcall` recursion guard (nested `#PF` propagates safely).
3. **Dynamic W^X code commit**
   - `allocDualRegion` allocates a new non-overlapping `DualCodeWx` region in a live sandbox, charging `Domain.MemBudgetPages` and returning a `regionId` for `writeDualCode` (kernel/host RW alias; ring-3 PTE remains RX-only).
   - `sealRegionRx` performs a one-way transition from `PrivateRwNx` or `DualCodeWx` to immutable `CodeRx`, permanently rejecting subsequent `writeDualCode`, `writeGuest`, or `protectPages ... ReadWrite` calls.

## Two-Layer Port Architecture

1. **CoreCLR PAL (minimal capability host)**
   - Implements threads, `%fs` TLS, virtual memory (`NoAccess` guard/reserve, `ReadWrite` commit, `ReadOnly` write-watch/freeze), `futex`-backed synchronization primitives, and `#PF` hardware exception translation (null reference, stack overflow guard, GC safepoint traps).
   - Zero Linux syscall emulation and zero ambient `/proc`, `/sys`, or global `/tmp` assumptions.
2. **Capability-backed `System.Native` & package loading**
   - Filesystem calls bind to the sandbox's scoped [`VfsScope`](../os/vfs_scope.fs).
   - Sockets and DNS bind to capability-scoped `netsvc` transports.
   - Assembly loading resolves closures over the read-only `Packages/1` provider via `AssemblyLoadContext` / TPA using immutable zero-copy `FrozenBuf` assets (no mutable global NuGet cache).

## `user/libc` Evolution

Building on the existing freestanding musl subset in [`user/libc/`](../user/libc/):

- Per-thread `%fs` TLS base setup integrated with `spawnThread`.
- Dynamic anonymous heap allocator backed by region commit/decommit syscalls.
- Freestanding `libc++` / `libc++abi` port (exceptions, RTTI, atomics over `futex`) for CoreCLR's C++ runtime.

## Phased Rollout

- **Phase 1 — NativeAOT & CoreCLR Interpreter:** brings up threads, `futex`, `NoAccess`/`ReadOnly`/`ReadWrite` guard pages, `#PF` upcalls, `System.Native`, and `Packages/1` assembly resolution with static `CodeRx` images only.
- **Phase 2 — RyuJIT:** enables dynamic code generation over `allocDualRegion` + `writeDualCode` + `sealRegionRx` without ever mapping `RWX` memory.
