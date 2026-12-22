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

All 29 ring-3 capability syscalls (`0x1001`..`0x101D`) match byte-for-byte between `rbt_pal.h` and `os/pal_probe.fs`, returning negative `-RBT_E*` codes on failure (`0x1001`..`0x101C` remain unchanged for `beam_guest.elf` / `jvm_guest.elf` / W5–W8 compatibility):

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
| `0x1014` | `RBT_SYS_VFS_OPEN` | Open/create a regular file in the isolated RAM-backed `VfsScope` handle table (`RBT_PAL_VFS_CAP_DEFAULT = 3`, `16` max fds, `64 KiB` / `32`-entry quota; args: `cap, path_ptr, path_len, open_rights`). Rejects wrong cap / `/` / `..` → `-RBT_EPERM`, revoked grant → `-RBT_EREVOKED`, invalid rights/path/dir → `-RBT_EINVAL`, missing RO file → `-RBT_ENOENT`. |
| `0x1015` | `RBT_SYS_VFS_READ` | Overflow-free offset read (`<= 64 KiB`) from an open `VfsScope` fd (args: `cap, fd, offset, dst, len`). Returns `0` at EOF; past EOF → `-RBT_EINVAL`; stale/unknown fd → `-RBT_ENOENT`; missing `READ` right → `-RBT_EPERM`. |
| `0x1016` | `RBT_SYS_VFS_WRITE` | Overflow-free atomic offset write (`<= 64 KiB` max write and per-file cap) through `VfsScope.write` (args: `cap, fd, offset, src, len`). Missing `WRITE` right → `-RBT_EPERM`; stale/unknown fd → `-RBT_ENOENT`; exceeds file/byte quota → `-RBT_ENOMEM`. |
| `0x1017` | `RBT_SYS_VFS_STAT` | Stat a relative path (or `""` for scope root dir) into a 16-byte `rbt_pal_vfs_stat_t` (`u32 is_dir; u32 reserved; i64 size;`; args: `cap, path_ptr, path_len, out_stat`). Rejects `/` / `..` / wrong cap → `-RBT_EPERM`, missing entry → `-RBT_ENOENT`. |
| `0x1018` | `RBT_SYS_VFS_CLOSE` | Release an open `VfsScope` fd slot (args: `cap, fd`). Double-close/unknown fd → `-RBT_ENOENT`; `fd <= 0` → `-RBT_EINVAL`. |
| `0x1019` | `RBT_SYS_VFS_UNLINK` | Delete a regular file (or empty dir) inside the scoped `VfsScope` grant (args: `cap, path_ptr, path_len`). Wrong cap / `/` / `..` → `-RBT_EPERM`; missing entry → `-RBT_ENOENT`. |
| `0x101A` | `RBT_SYS_VFS_MKDIR` | Create a directory inside the scoped `VfsScope` grant (args: `cap, path_ptr, path_len`). Wrong cap / ReadOnly / `/` / `..` / duplicate → `-RBT_EPERM`; revoked grant → `-RBT_EREVOKED`; control/DEL `>= 0x7F`/backslash/empty → `-RBT_EINVAL`; missing parent → `-RBT_ENOENT`. |
| `0x101B` | `RBT_SYS_VFS_LIST` | List bounded directory entries (`<= 64` per call) as 80-byte `rbt_pal_vfs_dirent_t` (`u32 is_dir; u32 name_len; i64 size; char name[64];`) into caller buffer with optional `r9` `uint64_t *out_total` (args: `cap, path_ptr, path_len, out_entries, max_entries, out_total`). Clean truncation returns `min(total, max_entries)` and writes full `total` to `*out_total` (`max_entries == 0` queries size only). Wrong cap / `/` / `..` → `-RBT_EPERM`; revoked → `-RBT_EREVOKED`; non-dir/bounds/overlap → `-RBT_EINVAL`; missing dir → `-RBT_ENOENT`. |
| `0x101C` | `RBT_SYS_VFS_REVOKE` | Revoke the pre-minted narrowed child VFS capability (`RBT_PAL_VFS_CHILD_CAP_DEFAULT = 4`, derived via `VfsScope.narrow` over `"sub"` with half quotas; args: `cap`). Calls `VfsScope.revoke` (idempotent on double-revoke); subsequent child-cap `open`/`read`/`write`/`stat`/`unlink`/`mkdir`/`list`/`rename` calls return `-RBT_EREVOKED` while root `vfsCapHandle = 3` continues working cleanly. Rejects revoking root `3` or unknown/non-VFS cap handles with `-RBT_EPERM`. |
| `0x101D` | `RBT_SYS_VFS_RENAME` | Atomically rename a regular file inside the scoped `VfsScope` grant (args: `cap, old_ptr, old_len, new_ptr, new_len`). Preserves contents and byte/entry quotas. Wrong cap / ReadOnly / `/` / `..` / duplicate dst → `-RBT_EPERM`; revoked grant → `-RBT_EREVOKED`; empty/control/DEL `>= 0x7F`/backslash/`.`/trailing slash/`//`/`> 56B` segment/dir source → `-RBT_EINVAL`; missing src or dst parent → `-RBT_ENOENT`. |

## Two-Layer Port Architecture

1. **CoreCLR PAL (`user/dotnet-pal/sys_native_rbt.{h,c}`)**
   - Freestanding (`-ffreestanding -nostdlib`, zero Linux syscalls, zero libc dependency) foundation layered over `rbt_pal.h`.
   - Implements `PalVirtualAllocEx` / `PalVirtualAlloc` / `PalVirtualProtect` (real `lpflOldProtect` via backwards-compatible `rbt_pal_protect_pages_ex` `r10` out-param; strict W^X with one-way exec latch) / `PalVirtualFreeEx` / `PalVirtualFree`:
     - GC-segment reserve/commit splitting (`PAL_MEM_RESERVE` → `NoAccess`, `PAL_MEM_COMMIT` → `ReadWrite`/`ReadOnly`/`ExecRead`, `PAL_MEM_DECOMMIT` → `NoAccess` retaining reservation, `PAL_MEM_RELEASE` → full release with `dwSize == 0` or exact size) in a pure-BSS mutex-protected reservation table (`32` reservations, `256` pages each, zero heap pointers), rejecting out-of-bounds commit, partial/interior/double release (`RBT_EINVAL`), and exec-page re-commit RW/decommit/release (`RBT_EACCES`).
     - Bounded reuse and multi-page split/coalesce accounting for unsealed `DualCodeWx` regions; sealed `CodeRx` permanently protected from free/reuse.
   - Implements `PalCreateThread` (16-byte-aligned SysV stack top), and race-free futex-backed 3-state mutex (`pal_mutex_t`), sequence-counted condvar (`pal_cond_t`), and manual/auto-reset events (`pal_event_t`).
   - Implements inline per-thread TLS slots (`PalTlsAlloc` / `PalTlsFree` / `PalTlsGet` / `PalTlsSet`) backed by `rbt_pal_tls_t.slots[]` with lock-free bitmap allocation and generation counters preventing stale reads on slot reuse.
   - Implements full-barrier `PalInterlocked{Increment,Decrement,Exchange,CompareExchange,Add}{32,64}` atomics, capability-only `PalPkgOpen`/`Read`/`Close` (no `PalGetModuleFileName` / ambient paths), and `PalWriteLog`.
   - Implements threads, `%fs` TLS, virtual memory (`NoAccess` guard/reserve, `ReadWrite` commit, `ReadOnly` write-watch/freeze), `futex`-backed synchronization primitives, and `#PF` hardware exception translation (null reference, stack overflow guard, GC safepoint traps).
   - Zero Linux syscall emulation and zero ambient `/proc`, `/sys`, or global `/tmp` assumptions.
2. **Capability-backed `System.Native` & package loading**
   - `SystemNative_GetCryptographicallySecureRandomBytes` (chunked `<= 4096`-byte `RBT_SYS_GET_RANDOM`, zeroing buffer on failure) and `SystemNative_GetTimestamp` / `SystemNative_GetTimestampResolution` (1 GHz monotonic nanoseconds).
   - Filesystem calls bind to the sandbox's scoped [`VfsScope`](../os/vfs_scope.fs) via capability-only `pal_vfs_cap_t` / `PalVfs{Open,Read,Write,Stat,Close,Unlink,Mkdir,List,Rename,Revoke}` wrappers routed to `RBT_SYS_VFS_*` (`0x1014`..`0x101D`) with dual ring-3 and ring-0 enforcement (zero ambient paths; ungranted/wrong-cap/absolute/`..`/insufficient-right calls fail closed with `RBT_EPERM`; revoked grants fail with `RBT_EREVOKED`). `PalVfsTruncate` enforces capability/right/argument guards and returns `RBT_ENOSYS` on valid granted caps pending `VfsScope.truncate`.
   - Sockets and DNS bind to capability-scoped `netsvc` transports via `pal_net_cap_t` / `PalNet{Socket,Connect,Send,Recv,Close,Resolve}` stubs (zero ambient sockets/DNS, ungranted/missing-right calls fail with `RBT_EPERM`, valid granted calls return `RBT_ENOSYS` pending ring-0 IPC binding).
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
    8. Wave 3 checks:
       - `os/pal_probe.fs` places `mainStackVa` (`0x8002000000`), `heapPoolVa` (`0x8002040000`), and `dualVaBase` (`0x8002080000` in W3; shifted to `0x8002100000` in W4) 32 MiB above `userWindowBase` so multi-MiB `.bss` guests (e.g. `beam_guest.elf`, `jvm_guest.elf`) load without overlap.
       - Multi-page `DualCodeWx` pool uses 1-page `UmSandbox` backing regions with monotonic logical `regionId`s (eliminating stale-id aliasing across VA reuse), per-region overflow-free `writeDualCode` chunking across page boundaries, and best-fit split/coalesce over recycled unsealed ranges without touching sealed `CodeRx` pages.
       - `test_pal_guest.c` verifies stale-rid denial after VA reuse, coalesce of adjacent freed ranges (`1 + 2 -> 3` pages), cross-page write, OOB write denial, split (`3 -> 1 sealed RX + 2 writable sibling`), independent sealing, re-coalesce adjacent to sealed `CodeRx`, `PalVirtualAllocEx`/`PalVirtualFreeEx` GC-segment reserve/commit/decommit/release (including out-of-bounds commit, partial/interior/double release, and exec-page rejection), and ungranted/ambient-path/traversal/granted `PalVfs*` & `PalNet*` capability stubs.
    9. Wave 4 checks:
       - `os/pal_probe.fs` raises `heapPoolPages` from `16` (64 KiB) to `128` (512 KiB, giving 64-page `jvm_guest.elf` 2× headroom) and shifts `dualVaBase` to `userWindowBase + 0x2100000L` (`0x8002100000`). All three probe windows remain inside the same 2 MiB PD entry (`0x8002000000..0x80021FFFFF`): `mainStackVa` (`+0x000000`, 16 KiB), `heapPoolVa` (`+0x040000`, 512 KiB ending `+0x0C0000`), and `dualVaBase` (`+0x100000`, 64 KiB ending `+0x110000`).
       - Optional `opt/fsc/pal-guest-mode` fw_cfg flag: when its trimmed value equals `"runtime"` (used by `beam_guest.elf`, `jvm_guest.elf`, etc.), `os/pal_probe.fs` checks zero faults, zero kills, zero deadlock, and `exitCode = 0L`, then prints `[PAL-PROBE] RUNTIME PASS (steps=<N> seenMask=0x<M> heapUsed=<P>)`. When absent or any other value (default `"pal-test"`), all strict 19-syscall `test_pal_guest.elf` assertions run unchanged (`[PAL-PROBE] ALL PASS`).
       - `#PF` write-watch dirty-card barrier test in `test_pal_guest.c` (alongside the existing `NoAccess` guard-page test): commits a heap page `RW`, writes sentinel words, protects it `RBT_PROT_READONLY`, triggers a ring-3 write `#PF` at `+512` (512-byte GC card 1) on a worker thread, traps `(error_code & 3) == 3` (`P=1, W=1`) in `fault_upcall_c`, records `1ULL << card_bit` in BSS `g_dirty_cards`, restores `RBT_PROT_READWRITE`, exits the faulting thread (clearing `UmSandbox.InFaultUpcall`), confirms the RO trap preserved the sentinel, replays the write on the restored `RW` page, and confirms both the landed value and dirty-card bit (`sawWriteWatchUpcall` verified in `os/pal_probe.fs` for `pal-test` mode).
    10. Wave 5 checks:
       - `RBT_SYS_VFS_OPEN`/`READ`/`WRITE`/`STAT`/`CLOSE`/`UNLINK` (`0x1014`..`0x1019`) bound to an isolated RAM-backed `VfsScope` handle table (`vfsCapHandle = 3`, `16` fds, `64 KiB` / `32`-entry quota, `VfsScope.revoke` + `VfsScope.retire` on teardown) inside `os/pal_probe.fs`, leaving `0x1001`..`0x1013`, `rbt_pal_entry` (`pal_main(uint64_t pkg_cap)`), and `opt/fsc/pal-guest-mode=runtime` (`beam_guest.elf`, `jvm_guest.elf`) completely untouched.
       - `user/dotnet-pal/sys_native_rbt.c` routes granted `PalVfs*` calls through the real syscalls (replacing `RBT_ENOSYS` on granted calls; also tightening DEL `>= 0x7F` rejection to match `VfsScope.validatePath`) while preserving `RBT_EPERM` fail-closed guards.
       - `user/dotnet-pal/test_pal_guest.c` verifies full create/open → write/append → stat → seek/read/EOF/OOB → close → double-close/stale/invalid-fd/buffer-cap rejection → reopen RO (rejecting ring-0 write on RO fd) → unlink → `RBT_ENOENT` round-trip, plus ring-0 direct `/` and `..` traversal rejections and wrong-cap `RBT_EPERM` checks (`ALL 25 syscalls` in `pal-test` mode).
    11. Wave 6 checks:
       - Extends the RAM-backed `VfsScope` syscall surface with `RBT_SYS_VFS_MKDIR` (`0x101A`), `RBT_SYS_VFS_LIST` (`0x101B`), and `RBT_SYS_VFS_REVOKE` (`0x101C`), keeping `0x1001`..`0x1019`, `rbt_pal_entry` (`pal_main(uint64_t pkg_cap)`), and `opt/fsc/pal-guest-mode=runtime` completely untouched.
       - `os/pal_probe.fs` pre-creates `"sub"` and narrows `vfsChildCapHandle = 4` from root `vfsCapHandle = 3` via `VfsScope.narrow` (`ReadWrite`, half byte/entry quotas), verifies `mkdir` (create/duplicate/missing-parent/collision/escape/control/DEL/no-write-right), `list` (empty/populated/sizing `max=0`/truncation `max=1` with `out_total`/non-dir/`ENOENT`/no-read-right/bounds), and `revoke` (deny root `3` & bogus caps with `-RBT_EPERM`, idempotent child `4` revoke, `-RBT_EREVOKED` on all 7 child VFS ops `open`/`read`/`write`/`stat`/`unlink`/`mkdir`/`list` tracked via `vfsRevokedOpsMask = 0x7F`, root `3` continues working cleanly and observes child's `"sub/nested/c.txt"`).
    12. Wave 7 checks:
       - Adds a grandchild VFS capability (`RBT_PAL_VFS_GC_CAP_DEFAULT = 5` / `vfsGrandchildCapHandle = 5L`) narrowed from `vfsChildCapHandle = 4L` over `"sub/gc"` with tight quotas (`vfsGrandchildByteQuota = 32L`, `vfsGrandchildEntryQuota = 2`), keeping syscall ABI `0x1001`..`0x101C` and `opt/fsc/pal-guest-mode=runtime` completely untouched.
       - `user/dotnet-pal/test_pal_guest.c` verifies grandchild scope isolation (`stat` of `"nested/c.txt"` → `RBT_ENOENT`, `"../nested/c.txt"` → `RBT_EPERM`), deterministic byte-quota exhaustion on `write` (`16/32` succeeds, `+17` and `33`-byte overwrite return `-RBT_ENOMEM` leaving `"q.txt"` intact at 16 bytes), deterministic entry-quota exhaustion on `mkdir` and create-`open` (`2/2` succeeds via `"q.txt"` + `"d1"`, `"d2"` and `"extra.txt"` return `-RBT_ENOMEM` without corrupting `"q.txt"`/`"d1"` or listing count), and cascade revocation when revoking child cap `4` (all 7 VFS ops on both child `4` and grandchild `5` return `-RBT_EREVOKED`, tracked separately in `vfsRevokedOpsMask = 0x7F` and `vfsGcRevokedOpsMask = 0x7F`), while root cap `3` stays live, verifies intact `"sub/gc/q.txt"`, `"sub/gc/d1"`, and `"sub/nested/c.txt"`, and cleans up.
    13. Wave 8 checks:
        - `os/vfs_scope.fs` does not currently define `rename` (nor `truncate`), so `0x1001`..`0x101C` syscall ABI, `os/pal_probe.fs`, and `opt/fsc/pal-guest-mode=runtime` remain untouched and backwards-compatible (`os/vfs_scope.fs` untouched).
        - Adds `PalVfsRename` and `PalVfsTruncate` wrappers in `user/dotnet-pal/sys_native_rbt.{h,c}` enforcing capability, write-right, relative-path containment (rejecting `/`, `..`, empty, control, DEL `>= 0x7F`, `\`, `> 56`-byte segments with `RBT_EPERM`/`RBT_EINVAL`), and fd/size bounds before returning `-1` with `RBT_ENOSYS` on valid granted caps.
        - Adds `VfsScope` edge-case stress tests in `user/dotnet-pal/test_pal_guest.c` (exit codes `143`..`149`): `PalVfsRename` / `PalVfsTruncate` contracts, `open` mode flags (`0`, unknown bits, RO/WO mismatches, dir-open, non-empty-unlink, write-only fd read denial, zero-length I/O), max-fd 16-fd exhaustion (`-RBT_ENOMEM`, no partial file create, double-close, slot reuse), max-path segment 56B boundary (57B rejected at ring-3 & ring-0, trailing/double slash, `.`, `\`, empty path, 56B end-to-end create/stat/list NUL-termination/read/unlink), concurrent reader+writer fd lifecycle in both close orders, and cross-cap fd isolation (root cap `3` rejected on child cap `4`'s fd).
    14. Wave 9 checks:
        - `os/vfs_scope.fs` adds `VfsScope.rename` (via backwards-compatible `Provider` optional hook, `createProviderWithRename`, `memStoreWithRename`, and `createMemProvider` so existing `BackingStore` callers and `jfsStore` remain source-compatible; `jfsStore` returns `Err BackendError` because JFS lacks atomic rename IPC) with full relative-path validation, `ReadWrite` check, revoked → `Revoked`, dir source → `IsDirectory`, missing src/dst parent → `NotFound`, existing dst → `AlreadyExists`.
        - Wires `RBT_SYS_VFS_RENAME` (`0x101D`) across `os/pal_probe.fs` (`allSyscallsMask = 0x1FFFFFFF`, `ALL 29 syscalls exercised`, `vfsRevokedOpsMask = 0xFF`, `vfsGcRevokedOpsMask = 0xFF`) and `user/dotnet-pal/{rbt_pal.h,rbt_pal.c,sys_native_rbt.h,sys_native_rbt.c}` (`PalVfsRename` replaces `RBT_ENOSYS` stub; `0x1001`..`0x101C` ABI and `opt/fsc/pal-guest-mode=runtime` untouched).
        - `user/dotnet-pal/test_pal_guest.c` (exit codes `150`..`154`, plus updated `143`/`134`/`141`) verifies same-dir and cross-dir file rename, exact data preservation, old path `ENOENT`, duplicate dst & self-rename denied (`RBT_EPERM`), missing src/parent `ENOENT`, dir source `EINVAL`, write-only cap rename, invalid/traversal/bad-cap rejections at both ring-3 and ring-0, revoked child cap `4` & cascade-revoked grandchild cap `5` `-RBT_EREVOKED`, and root cap `3` rename + cleanup.
    15. **Live KVM status:** Wave 1 `test_pal_guest.elf` + `os/pal_probe.fs` passed all 19 syscalls on live `vst` KVM (`ALL 19 syscalls exercised in 52 steps`, `ALL PASS`, `task-7260`). Wave 4 passed **19/19 live `vst` KVM checks** (including 512 KiB heap pool, `opt/fsc/pal-guest-mode=runtime`, and `#PF` write-watch dirty-card barrier). Wave 5 passed live `vst` KVM (`task-7836`: `ALL 25 syscalls exercised in 143 steps`, `[PAL-PROBE] Packages/1 + VfsScope RAM store ready`, `[PAL-LOG] dotnet-pal W5: VM reserve/commit, VfsScope syscalls, net stubs, dual OK`, `[PAL-PROBE] ALL PASS`). Wave 6 passed live `vst` KVM at `190b1fb` (`ALL 28 syscalls exercised in 198 steps`, `[PAL-LOG] dotnet-pal W6: VfsScope mkdir/list/revoke, child cap isolation, dual OK`, `[PAL-PROBE] ALL PASS`, `23/23 PASS` suite pushed to Forge!). Live QEMU execution of Wave 7, Wave 8, and Wave 9 is pending `vst` confirmation; GCC build, static/W^X/symbol audit, ABI cross-check, and full 353-file `rbtc --kernel` check run locally.
