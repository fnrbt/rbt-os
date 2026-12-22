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

## Capability Syscall ABI (`user/dotnet-pal/rbt_pal.h`, `os/pal_probe.fs`)

All 19 ring-3 capability syscalls (`0x1001`..`0x1013`) match byte-for-byte between `rbt_pal.h` and `os/pal_probe.fs`, returning negative `-RBT_E*` codes on failure:

| Number | Symbol | Backing primitive / contract |
| --- | --- | --- |
| `0x1001` | `RBT_SYS_ALLOC_PAGES` | Allocate anonymous pages (`NoAccess`/`ReadOnly`/`ReadWrite`/`ExecRead`, no `RWX`). |
| `0x1002` | `RBT_SYS_FREE_PAGES` | Scrub and return anonymous heap pool pages or unsealed `DualCodeWx` regions to `NoAccess` for reuse (sealed `CodeRx` and latched-exec pages permanently rejected with `-RBT_EACCES`). |
| `0x1003` | `RBT_SYS_PROTECT_PAGES` | `UmSandbox.protectPages` with per-page VMA tracking and optional `r10` `out_old_prot` out-param (backwards-compatible; rejects `CodeRx`, `DualCodeWx`, and latched-exec → `ReadWrite` with `-RBT_EACCES` without clobbering `out_old_prot`). |
| `0x1004` | `RBT_SYS_SPAWN_THREAD` | `UmSandbox.spawnThread` (shared CR3, RX entry, 16-byte-aligned RW stack). |
| `0x1005` | `RBT_SYS_EXIT_THREAD` | `UmSandbox.exitThread` (completes active `#PF` upcall when applicable). |
| `0x1006` | `RBT_SYS_FUTEX_WAIT` | `UmSandbox.futexWait` (4-byte-aligned readable guest word). |
| `0x1007` | `RBT_SYS_FUTEX_WAKE` | `UmSandbox.futexWake`. |
| `0x1008` | `RBT_SYS_SET_FS_BASE` | `UmSandbox.setThreadFsBase` (per-thread `%fs` TLS / errno slot). |
| `0x1009` | `RBT_SYS_REGISTER_FAULT_UPCALL` | `UmSandbox.registerFaultUpcall` (RX ring-3 `#PF` trampoline). |
| `0x100A` | `RBT_SYS_CLOCK_NOW_NS` | Monotonic nanosecond clock read into validated guest pointer. |
| `0x100B` | `RBT_SYS_GET_RANDOM` | Bounded entropy fill (`<= 4096` bytes per call). |
| `0x100C` | `RBT_SYS_PKG_OPEN_ASSET` | Content-addressed SHA-256 `(hash_hi, hash_lo)` lookup over provisioned `Packages/1` assets into a real kernel `FrozenBuf` handle (zero paths; unknown hash → `-RBT_ENOENT`, wrong cap → `-RBT_EPERM`). |
| `0x100D` | `RBT_SYS_EXIT` | Terminate sandbox with exit code. |
| `0x100E` | `RBT_SYS_ALLOC_DUAL_CODE` | `UmSandbox.allocDualRegion` (returns non-negative `regionId`, writes RX VA to pre-validated `out_va`). |
| `0x100F` | `RBT_SYS_WRITE_DUAL_CODE` | `UmSandbox.writeDualCode` on guest-owned tracked `DualCodeWx` regions only (overflow-free bounds checks). |
| `0x1010` | `RBT_SYS_SEAL_CODE_RX` | One-way `UmSandbox.sealRegionRx` on tracked `DualCodeWx` regions → immutable `CodeRx`. |
| `0x1011` | `RBT_SYS_PKG_READ_ASSET` | Overflow-free slice read from an open `FrozenBuf` asset handle (`0` at EOF; invalid offset → `-RBT_EINVAL`; closed/stale → `-RBT_ENOENT`). |
| `0x1012` | `RBT_SYS_PKG_CLOSE_ASSET` | Release `FrozenBuf` grant and invalidate handle so stale reads/double-closes fail. |
| `0x1013` | `RBT_SYS_WRITE_LOG` | Bounded (`<= 256` bytes), sanitized capability log write (`RBT_PAL_LOG_CAP_DEFAULT = 2`; zero ambient stdout; invalid cap → `-RBT_EPERM`). |

## Two-Layer Port Architecture

1. **CoreCLR PAL (`user/dotnet-pal/sys_native_rbt.{h,c}`)**
   - Freestanding (`-ffreestanding -nostdlib`, zero Linux syscalls, zero libc dependency) foundation layered over `rbt_pal.h`.
   - Implements `PalVirtualAlloc` / `PalVirtualProtect` (real `lpflOldProtect` via backwards-compatible `rbt_pal_protect_pages_ex` `r10` out-param; strict W^X with one-way exec latch) / `PalVirtualFree` (bounded reuse accounting for anonymous heap and unsealed `DualCodeWx` regions; sealed `CodeRx` permanently protected from free/reuse), `PalCreateThread` (16-byte-aligned SysV stack top), and race-free futex-backed 3-state mutex (`pal_mutex_t`), sequence-counted condvar (`pal_cond_t`), and manual/auto-reset events (`pal_event_t`).
   - Implements inline per-thread TLS slots (`PalTlsAlloc` / `PalTlsFree` / `PalTlsGet` / `PalTlsSet`) backed by `rbt_pal_tls_t.slots[]` with lock-free bitmap allocation and generation counters preventing stale reads on slot reuse.
   - Implements full-barrier `PalInterlocked{Increment,Decrement,Exchange,CompareExchange,Add}{32,64}` atomics, capability-only `PalPkgOpen`/`Read`/`Close` (no `PalGetModuleFileName` / ambient paths), and `PalWriteLog`.
   - Implements threads, `%fs` TLS, virtual memory (`NoAccess` guard/reserve, `ReadWrite` commit, `ReadOnly` write-watch/freeze), `futex`-backed synchronization primitives, and `#PF` hardware exception translation (null reference, stack overflow guard, GC safepoint traps).
   - Zero Linux syscall emulation and zero ambient `/proc`, `/sys`, or global `/tmp` assumptions.
2. **Capability-backed `System.Native` & package loading**
   - `SystemNative_GetCryptographicallySecureRandomBytes` (chunked `<= 4096`-byte `RBT_SYS_GET_RANDOM`, zeroing buffer on failure) and `SystemNative_GetTimestamp` / `SystemNative_GetTimestampResolution` (1 GHz monotonic nanoseconds).
   - Filesystem calls bind to the sandbox's scoped [`VfsScope`](../os/vfs_scope.fs).
   - Sockets and DNS bind to capability-scoped `netsvc` transports.
   - Assembly loading resolves closures over the read-only `Packages/1` provider via `AssemblyLoadContext` / TPA using immutable zero-copy `FrozenBuf` asset handles (`RBT_SYS_PKG_OPEN_ASSET` / `RBT_SYS_PKG_READ_ASSET` / `RBT_SYS_PKG_CLOSE_ASSET`, no mutable global NuGet cache).

## `user/libc` Evolution

Building on the existing freestanding musl subset in [`user/libc/`](../user/libc/):

- Per-thread `%fs` TLS base setup integrated with `spawnThread`.
- Dynamic anonymous heap allocator backed by region commit/decommit syscalls.
- Freestanding `libc++` / `libc++abi` port (exceptions, RTTI, atomics over `futex`) for CoreCLR's C++ runtime.

## Phased Rollout

- **Phase 1 — NativeAOT & CoreCLR Interpreter:** brings up threads, `futex`, `NoAccess`/`ReadOnly`/`ReadWrite` guard pages, `#PF` upcalls, `System.Native`, and `Packages/1` assembly resolution with static `CodeRx` images only.
- **Phase 2 — RyuJIT:** enables dynamic code generation over `allocDualRegion` + `writeDualCode` + `sealRegionRx` without ever mapping `RWX` memory.
  - **Verification flow (`user/dotnet-pal/test_pal_guest.c` + `os/pal_probe.fs`):**
    1. `rbt_pal_alloc_dual_code(0, 1, &code_va)` allocates a `DualCodeWx` region (ring-3 PTE remains RX-only) and records its `regionId` in the sandbox's tracked dual-region list.
    2. `rbt_pal_write_dual_code` emits x86-64 machine code (`mov eax, edi; add eax, 41; ret`) through the kernel RW alias.
    3. `rbt_pal_seal_code_rx` performs the one-way transition to immutable `CodeRx`.
    4. The guest calls `code_va` directly and asserts `fn(1) == 42` and `fn(100) == 141`.
    5. Post-seal `rbt_pal_write_dual_code` must return `-RBT_EACCES` / `-RBT_EPERM`, and `rbt_pal_protect_pages(..., RBT_PROT_READWRITE)` must fail with `-RBT_EACCES`.
    6. Multi-asset `Packages/1` SHA-256 content-hash lookup (`hello.txt` + `config.txt`), unknown-hash `-RBT_ENOENT`, wrong-capability `-RBT_EPERM`, full/slice/EOF/OOB read → close → stale read/double-close rejection, and bounded capability `PalWriteLog` (including zero-cap `-RBT_EPERM` rejection).
    7. Wave 2 checks: `lpflOldProtect` transitions (`RW -> RO -> RW`, `RW -> NoAccess -> RW`, `RW -> RX` reject-upgrade back to `RW` preserving sentinel and rejecting free), unsealed `DualCodeWx` scrub/free/reuse (same VA recycled) vs sealed `CodeRx` permanent non-freeability, `PalTls*` per-thread isolation and generation-safe reuse across worker threads, `PalInterlocked*` 32/64-bit atomics, and manual/auto-reset `pal_event_t` primitives.
    8. Note: live QEMU execution of the updated `pal_probe.fs` + `test_pal_guest.elf` is deferred out of this offline environment; compilation, static/ABI audits, and full `rbtc --kernel` type/codegen verification are run locally.
