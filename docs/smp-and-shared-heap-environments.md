# SMP and Shared-Heap Compatibility Environments

Design and ABI reference for how `rbt-os` reconciles its **share-nothing native SMP actor model** with the **shared-address-space multithreading** required by the **C environment (`rbt_c`)** and **NT environment (`rbt_nt`)**.

> **Architectural context:** This design extends RBT-OS's capability boundary *inside* the OS and environment runtimes rather than sandboxing only at the process perimeter. See [Pushing the Capability Model Deep into the OS](trusted-code-and-loading.md#6-pushing-the-capability-model-deep-into-the-os-itself).

---

## 1. Terminology: C Environment vs. POSIX SDK vs. NT Environment

`rbt-os` deliberately separates the **runtime ABI environment** shipped inside the OS from the **POSIX build/shell toolchain** that stays outside the OS:

| Term | Artifact / Path | What It Is | What It Is **Not** |
| --- | --- | --- | --- |
| **C environment (`rbt_c`)** | `librbt_c.so.1` (`user/environments/c/`, `user/libc/rbt_c.h`) + ELF facades (`libc.musl-x86_64.so.1`, `libEGL.so.1`, `libGLESv2.so.2`, `libvulkan.so.1`) | Pure-F# capability-scoped C runtime, pthreads/futex/VMM/signals, graphics, and `Video/1` (`libva.so.2`) running natively inside a ring-3 `UserProcess`. | Not a full POSIX OS; ships no ambient `/`, no `fork()` CoW, no `bash`/`sed`/`make`, and no global namespace. |
| **POSIX environment / SDK** | `tools/rbt-posix-sdk/` (`rbt-cc`, `rbt-posix.ld`) | Linux/Podman cross-compile container (hosted inside the Linux service VM) providing a full POSIX shell and build userland that cross-compiles strict-W^X ELFs targeting the **`rbt_c`** C environment. | Never shipped as an ambient shell inside `rbt-os` itself. |
| **NT environment (`rbt_nt`)** | Canonical `rbt_nt.dll` + 26 code-free PE facades (see [pure-fsharp-nt-architecture.md](pure-fsharp-nt-architecture.md)) | Pure-F# shared-`.text` Win64 PE environment (Waves 1–3) running over the exact same ring-3 SMP syscalls (`0x63`–`0x66`) and capability grants. | Not a kernel-mode `win32k.sys` or ambient `C:\` / `\BaseNamedObjects` Windows clone. |

*(Note: `user/environments/posix/` and `user/libc/rbt_posix.*` were cleanly renamed to `user/environments/c/` and `user/libc/rbt_c.*` in staging; `tools/rbt-posix-sdk/` keeps the `posix` name specifically because it is the POSIX build-container SDK.)*

---

## 2. Two SMP Models: Native Share-Nothing vs. Shared-Address-Space

### Native RBT-OS SMP (Zero Shared-Heap Threads)
Native F# apps, OS services, and loadable `.rbo` actors **never** share a mutable GC heap across CPU cores:
- Concurrency is **multi-core independent actors/processes**, each with its own private moving GC heap and explicit capability ports.
- Bulk data moves across cores via immutable or ref-counted off-heap **`SharedRegion` / `EnvBuf`** grants over lock-free **`RingLink`** queues — zero stop-the-world cross-core GC pauses and zero shared-heap lock contention.

### Shared-Address-Space SMP for `rbt_c` and `rbt_nt`
Foreign C/C++ and Win64 programs expect POSIX `pthreads` or Win32 `CreateThread` threads sharing one virtual address space (`CR3`) with coherent `mmap`/`VirtualAlloc`, TLS/TEB registers, and futex synchronization:
- **Decoupled `AddressSpace` and `UserThread`:** [`os/user_process.fs`](../os/user_process.fs) separates per-address-space state (`CR3`, VMA/VAD map, `EnvMemory` page budget, futex wait queues, exception handler registration) from per-thread execution state (`UserThread`: `tid`, saved GPRs, `FS_BASE`, `GS_BASE`, alt-stack, `InExceptionHandler`).
- **Zero TLB-shootdown tax on 1-thread native processes:** `AddressSpace` tracks active running CPUs (`ActiveCpuMask`). When only one thread exists (all native single-thread ring-3 processes and workers), `VM_OP_DECOMMIT`, `VM_OP_RELEASE`, and `VM_OP_PROTECT` execute local `invlpg` with **zero cross-core IPIs**. Cross-core TLB shootdowns (`pageTlbShootdownMask`) fire only when sibling `UserThread`s of the same `AddressSpace` are concurrently active on other APs.
- **Per-CPU `SWAPGS` discipline:** Every AP builds its own `Ring3Gate` when SMP ring-3 is enabled (`fw_cfg opt/fsc/smp-ring3` / `opt/fsc/supervision-ap` or `Proc.smpRing3Enable` before `bootAPs ()`). The hardware `ring3Template` executes `SWAPGS` on ring-3 entry (before `IRETQ`) and on every CPL3 exit (`SYSCALL`, CPL3 timer, CPL3 exceptions), keeping kernel `IA32_GS_BASE` (`0xC0000101`) per-CPU while staging user `GS_BASE` (Win64 TEB) in `IA32_KERNEL_GS_BASE` (`0xC0000102`).

---

## 3. RBT-OS SMP Ring-3 Syscall ABI (`0x63`–`0x66`)

Register convention: `RAX = syscall number`, arguments in `RDI (op), RSI (a1), RDX (a2), R10 (a3), R8 (a4), R9 (a5)`, return value in `RAX`.
Common negative errnos: `-1` (`EPERM`/revoked), `-2` (`ENOENT`), `-4` (`EINTR`), `-11` (`EAGAIN`), `-12` (`ENOMEM`), `-13` (`EACCES`/W^X violation), `-22` (`EINVAL`), `-38` (`ENOSYS`), `-110` (`ETIMEDOUT`).

### 3.1 Syscall `0x63` — Extended W^X `EnvMemory`
Legacy capability-grant ops `0..7` remain unchanged (`op = 8` continues to return `-1`). Virtual memory ops `16..22` enforce strict W^X (`W && X` always fails closed with `-13` `EACCES`) and debit physical pages strictly from the process's `UserProcess.Domain` / `EnvMemory` budget:

| `RDI` (op) | Name | Arguments (`RSI`, `RDX`, `R10`, `R8`) | Return (`RAX`) |
| ---: | --- | --- | --- |
| `16` (`0x10`) | `VM_OP_RESERVE` | `hintVa`, `sizeBytes`, `flags` (`1`=`LOW_VA` `< 4 GiB`, `2`=`FIXED`), `0` | Base VA (`> 0`) or negative errno |
| `17` (`0x11`) | `VM_OP_COMMIT` | `va`, `sizeBytes`, `prot` (`1`=RO, `3`=RW, `0x101`=GUARD_RO, `0x103`=GUARD_RW), `0` | `0` or negative errno (`-13` on W&&X or direct RX commit) |
| `18` (`0x12`) | `VM_OP_DECOMMIT` | `va`, `sizeBytes`, `0`, `0` | `0` or negative errno (shootdown + free frames, keep VA reserved) |
| `19` (`0x13`) | `VM_OP_RELEASE` | `va`, `sizeBytes`, `0`, `0` | `0` or negative errno (shootdown + release VA or `MAP_SHARED`) |
| `20` (`0x14`) | `VM_OP_PROTECT` | `va`, `sizeBytes`, `newProt` (`0`/`1`/`3`/`5`/`0x101`/`0x103`), `0` | Previous `prot` (`>= 0`) or negative errno (`-13` on W&&X) |
| `21` (`0x15`) | `VM_OP_QUERY` | `va`, `outBufVa` (`0` = packed return, non-zero = 32B struct), `0`, `0` | `0` (if `outBufVa <> 0`) or `(state << 32) \| prot` |
| `22` (`0x16`) | `VM_OP_MAP_SHARED` | `grantId`, `hintVa` (`0`=auto), `offsetPages`, `(prot << 32) \| mapPages` (`prot` in `1`/`3`/`5`) | Mapped VA (`> 0`) or negative errno (`-13` on W&&X) |

**`RbtVmQueryInfo` (32 bytes, little-endian, written at `outBufVa`):**
- `+0x00` (8B): `BaseVa`
- `+0x08` (8B): `SizeBytes`
- `+0x10` (8B): `State` (`0`=FREE, `1`=RESERVED, `2`=COMMITTED)
- `+0x18` (8B): `Prot` (`0`=NOACCESS, `1`=RO, `3`=RW, `5`=RX, `0x101`=GUARD_RO, `0x103`=GUARD_RW)

**Low-VA (`VM_FLAG_LOW_VA = 1`):** `os/page.fs` reserves the `PML4[0]` low-VA window (`pageLowBase = 0x90000000L`, `pageLowLimit = 0xC0000000L`, gated by `pageLowActive ()`) to serve 32-bit-tagged pointer allocators in Win64 games/runtimes (e.g. Crysis `CNodeAllocator`) and 32-bit `PE32` WoW64 address spaces without weakening W^X.

### 3.2 Syscall `0x64` — `SYS_FUTEX`
Keyed on `(AddressSpace.Id, userVa)` (4-byte aligned, verified readable in user space):

| `RDI` (op) | Name | Arguments (`RSI`, `RDX`, `R10`, `R8`) | Return (`RAX`) |
| ---: | --- | --- | --- |
| `0` | `FUTEX_WAIT` | `uaddr`, `expected` (i32), `timeoutNs` (`0`=infinite), `0` | `0` (woken), `-11` (`EAGAIN`), `-110` (`ETIMEDOUT`), `-22` |
| `1` | `FUTEX_WAKE` | `uaddr`, `maxCount`, `0`, `0` | Count woken (`>= 0`) or negative errno |
| `2` | `FUTEX_WAIT_BITSET` | `uaddr`, `expected` (i32), `timeoutNs`, `bitset` (u32, non-zero) | `0`, `-11`, `-110`, `-22` |
| `3` | `FUTEX_WAKE_BITSET` | `uaddr`, `maxCount`, `bitset` (u32, non-zero), `0` | Count woken (`>= 0`) or negative errno |
| `4` | `FUTEX_REQUEUE` | `uaddr`, `wakeCount`, `requeueCount`, `uaddr2` | `woken + requeued` (`>= 0`) or negative errno |

### 3.3 Syscall `0x65` — `SYS_THREAD_CTL`
Canonical user VA bounds for `FS_BASE` / `GS_BASE`: `0` (cleared) or `0x0000000000010000 .. 0x00007FFFFFFFF000`.

| `RDI` (op) | Name | Arguments (`RSI`, `RDX`, `R10`, `R8`, `R9`) | Return (`RAX`) |
| ---: | --- | --- | --- |
| `0` | `GET_TID` | — | `tid` (`0` = main thread, `>= 1` = `UserThread`) |
| `1` | `SET_FS_BASE` | `fsBase` | `0` or `-22` (`EINVAL`) |
| `2` | `SET_GS_BASE` | `gsBase` | `0` or `-22` (`EINVAL`) |
| `3` | `CREATE_THREAD` | `entryVa`, `stackVa`, `arg0`, `tlsFsBase`, `tlsGsBase` | New `tid` (`> 0`) or negative errno |
| `4` | `EXIT_THREAD` | `exitCode` | `0` |
| `5` | `YIELD` | — | `0` |
| `6` | `GET_FS_BASE` | — | Current `FsBase` |
| `7` | `GET_GS_BASE` | — | Current `GsBase` |

### 3.4 Syscall `0x66` — `SYS_EXCEPTION_CTL` & One-Shot `PAGE_GUARD`

| `RDI` (op) | Name | Arguments (`RSI`, `RDX`) | Return (`RAX`) |
| ---: | --- | --- | --- |
| `0` | `EXC_OP_SET_HANDLER` | `handlerRip` (`0` = clear, else canonical `ExecRead` VA) | `0` or `-22` (`EINVAL`) |
| `1` | `EXC_OP_GET_HANDLER` | — | Registered `handlerRip` (`0` if none) |
| `2` | `EXC_OP_SET_ALT_STACK` | `altStackTop` (16B aligned), `altStackSize` (`>= 4096`) | `0` or `-22` (`EINVAL`) |
| `3` | `EXC_OP_RETURN` | `frameVa` (`0` = clear `InExceptionHandler`, else `RbtUserExceptionFrame*`) | Restored `RAX` (or `0`) or `-22` |

**Trampoline entry state:** `RIP = handlerRip`, `RSP = frameVa - 8` (`RSP % 16 == 8`, `[RSP] = 0`), `RDI = RCX = frameVa` (simultaneously valid SysV and Win64 arg1), `RSI = ExceptionCode`, `RDX = Vector`, `RFLAGS = 0x202`.

**`RbtUserExceptionFrame` binary layout (224 bytes, little-endian, 16-byte aligned):**

| Offset | Size | Field | Value / Notes |
| ---: | ---: | --- | --- |
| `0x00` | 8 | `Magic` | `0x5242544558434631` (`"RBTEXCF1"`) |
| `0x08` | 4 | `Version` | `1` |
| `0x0C` | 4 | `Vector` | x86-64 vector (`0`=#DE, `1`=#DB, `3`=#BP, `6`=#UD, `12`=#SS, `13`=#GP, `14`=#PF, `16`=#MF, `17`=#AC, `19`=#XM) |
| `0x10` | 8 | `ExceptionCode` | `0x80000001` GUARD_PAGE, `0xC0000005` AV, `0xC000001D` ILL, `0xC0000094` DIV0, `0xC000008D` FLT, `0x80000003` BP, `0xC00000FD` STK_OVF |
| `0x18` | 8 | `ErrorCode` | Hardware error code (`0` if vector pushes none) |
| `0x20` | 8 | `Cr2` | Faulting VA on `#PF`, `0` otherwise |
| `0x28` | 8 | `Rip` | Faulting `RIP` |
| `0x30` | 8 | `Rsp` | Faulting `RSP` |
| `0x38` | 8 | `Rflags` | Sanitized user `RFLAGS` |
| `0x40..0xB0` | 120 | `Rax..R15` | `Rax(0x40)`, `Rbx(0x48)`, `Rcx(0x50)`, `Rdx(0x58)`, `Rsi(0x60)`, `Rdi(0x68)`, `Rbp(0x70)`, `R8(0x78)`..`R15(0xB0)` |
| `0xB8` | 8 | `FsBase` | Thread `FS_BASE` |
| `0xC0` | 8 | `GsBase` | Thread `GS_BASE` |
| `0xC8` | 8 | `ThreadId` | Faulting thread ID (`0` = main) |
| `0xD0` | 8 | `Flags` | Bit 0: `1` = delivered on alt-stack; Bit 1: `1` = one-shot `PAGE_GUARD` cleared |
| `0xD8` | 8 | `Reserved` | `0` |

**One-shot `PAGE_GUARD`:** On first fault touching a `GUARD_RO` (`0x101`) or `GUARD_RW` (`0x103`) page, the kernel clears the guard bit atomically, restores underlying `RO`/`RW` protection, sets `Flags` bit 1, and delivers `0x80000001` (`STATUS_GUARD_PAGE_VIOLATION`) to the registered handler so NT stack expansion (`NtVad`) or POSIX guard handlers can commit the next page and resume cleanly.

---

## 4. Generic Shared-Heap SMP Runtime (`SharedRuntime.fs`)

Both `librbt_c.so.1` and `rbt_nt.dll` are compiled with `rbtc --shared` (single private moving GC heap per loaded environment image per process). Phase 2 upgrades `rbt-compiler/compiler/Native/SharedRuntime.fs` and `NativeHostPack.fs` so any multi-threaded ELF `.so` or Win64 PE `.dll` compiled by `rbtc` is SMP-safe and re-entrant without C glue:

1. **Zero-syscall TLS thread identity:**
   - **ELF (`librbt_c.so.1`):** reads `%fs:0` (glibc, musl, and RBT-OS `rbt_pal_tls_t` self-pointer).
   - **Win64 PE (`rbt_nt.dll`):** reads `%gs:0x30` (`TEB.NtTib.Self`).
2. **Re-entrant SMP heap gate (`.Lrbt_lock_state` / `.Lrbt_lock_owner` / `.Lrbt_lock_depth`):**
   - **Fast path:** 1 TLS load + owner comparison + 1 `lock cmpxchgl` (`0 -> 1`) — zero syscalls.
   - **Same-thread re-entry:** increments `.Lrbt_lock_depth` without blocking and chains a 112-byte stack anchor (`anchorBytes = 112`) that saves the outer entry's `prevActive`, `rootHead`, `exnValue` (kept rooted by the inner anchor's exact-root bitmap frame), `handlers`, and `savedDepth`.
   - **Contended slow path:** ELF runs a short 64-iteration `pause` spin followed by a Drepper 3-state futex mutex (`state = 2` wakes waiters; falls back to bounded `pause` on `-ENOSYS`); Win64 PE runs an adaptive exponential `pause` backoff (`1..256`) with **zero** external DLL imports.
3. **Atomic `initOnce` (`.Lrbt_init_state`):** Transitions `0 (uninit) -> 1 (initializing) -> 2 (ready)` via `lock cmpxchgl` under the heap lock, guaranteeing `rt_heap_window_init` and `<main>` execute exactly once even under a multi-thread cold-start barrier race. Lowering rejects `rbt_heap_leave` and foreign callbacks inside `<main>`.
4. **Blocking-call release (`rbt_heap_leave` / `rbt_heap_reenter`):**
   - Marked `inlSafepoint` (`NeverSafepoints = false; Allocates = true`) in `NativeHostPack.fs` so callers spill and link all live GC roots into `GcRootSpillBase` before parking.
   - `rbt_heap_leave ()` calls `__rbt_suspend`, releases the shared-heap lock, switches `R14` to the entry's private anchor, and returns an opaque token (`0` if the heap was never activated). Other OS threads can enter, allocate, and collect freely while this thread blocks in `SYS_FUTEX` / I/O / `WaitForMultipleObjects`.
   - `rbt_heap_reenter token` reacquires the gate, restores `R14`, `R12` (`AllocPtr`), exception chain, and moves the thread's root segment back to the head of `GcRootSpillBase`.
5. **Cleaner-owned off-heap buffers (`EnvBuf` + `cleaner_pop_fired`):**
   - `NativeHostPack.fs` adds `cleaner_pop_fired ()` (atomic LIFO pop from `FiredBase`/`FiredCount` under the heap lock), `cleaner_fired_count ()`, `cleaner_count ()`, and `gc_count ()`.
   - **`EnvironmentBuffers` (`EnvBuf.fs`)** mirrors the kernel's `BufRef` pattern for user environments: off-heap page allocations and `Shm/1` mappings are wrapped in ref-counted `BufRef` handles whose reclamation runs uniformly through the GC cleaner path (`cleaner_add` + `cleaner_pop_fired` under `--external-heap`, or `WeakKeyRecord` + `gc_count` fallback). Internal F# code passes `BufRef` as an ordinary value with **zero manual multi-bail-point free paths**, while optional idempotent `release` acts strictly as a generational boundary optimization (zero double-free, zero ABA).

---

## 5. Pure-F# `rbt_c` SMP Subsystems

The `rbt_c` C environment (`user/environments/c/smp/`) implements POSIX threading, synchronization, W^X VMM, and signals directly on syscalls `0x63`–`0x66` with all TCBs, VMA records, and signal tables kept in off-heap pages (zero moving-GC pressure, async-signal-safe):

- **`CSmpPal.fs`:** Routes RBT-OS native mode (`flags = 1`) to syscalls `0x63`–`0x66`, brackets blocking calls with `rbt_heap_leave` / `rbt_heap_reenter` hooks, and provides Linux host-ops (`flags = 2`) and FSI test backends.
- **`CThread.fs`:** `pthread_create`/`join`/`detach`/`self`, mutex/condvar/rwlock/barrier/once/semaphore backed by `SYS_FUTEX`, `pthread_key_*` TLS, and off-heap thread stacks bounded by `PROT_NONE` guard pages.
- **`CMmap.fs`:** `mmap`/`munmap`/`mprotect`/`madvise` (strict W^X: `PROT_WRITE | PROT_EXEC` always fails closed with `MAP_FAILED`/`-1` + `EACCES`) and `sigaction`/`sigaltstack`/`sigprocmask`/`signal`/`raise` dispatching `0x66` CPU faults (`#PF`, `#DE`, `#XM`, `#UD`, `#BP`, `#GP`, `#AC`, `#SS`, `#NP`) to `siginfo_t` (`si_addr = Cr2`).

---

## 6. WoW64 Compatibility Mode Reuse *(Built & Verified in Staging — 136/136 PASS)*

The SMP ring-3 primitives in Sections 3–4 allow 32-bit Windows (`PE32`) apps to run natively in hardware Compatibility Mode (`CS = 0x23 <-> CS = 0x33`) **without** building a 32-bit F# compiler backend:
- 32-bit images, stacks, and heaps sit in the `< 4 GiB` `PML4[0]` low-VA space (`0x63` `VM_FLAG_LOW_VA`).
- Dual per-thread segment bases (`0x65` `SET_FS_BASE` / `SET_GS_BASE`) hold **`FS_BASE = TEB32`** and **`GS_BASE = TEB64`** simultaneously — keeping `SharedRuntime.fs`'s `%gs:0x30` lock-owner check valid without extra syscalls.
- Auto-generated 32-bit PE32 thunk DLLs far-jump (`jmp 0x33:thunk64`, "Heaven's Gate") into 64-bit Long Mode, widen 32-bit pointers/handles/structs, call straight into the single canonical 64-bit `rbt_nt.dll`, and `retf` back to `CS = 0x23`. See [pure-fsharp-nt-architecture.md](pure-fsharp-nt-architecture.md#4-wow64-32-bit-windows-apps-on-canonical-64-bit-nt).

---

## 7. Verification Status

| Component | Status | Evidence |
| --- | --- | --- |
| **Phase 1: Kernel SMP Ring-3 (`0x63`–`0x66`, `SWAPGS`, `UserThread`, `PAGE_GUARD`)** | **Built & verified (staging)** | 10 pure-F# files (+2,131 net LOC); freestanding `rbtc` builds clean for both `os/files.txt` (272 inputs) and `os/files_desktop.txt` (606 inputs); **3,257/3,257** host assertions pass (`test_smp_ring3.fsx` 745 + `test_user_process.fsx` 602 + `test_user_supervision.fsx` 875 + `test_env_memory.sh` 733 + `test_shm_block_cap.fsx` 302); `check_hw_abstraction.sh` reports 0 raw violations. |
| **Phase 2: `rbt-compiler` Shared-Heap SMP Runtime (`SharedRuntime.fs`, `NativeHostPack.fs`)** | **Built & verified (staging)** | `rbt-compiler-smp-shared-heap.patch` verified on both Linux ELF (`libtest_smp.so` / `test_smp_linux`) and Win64 PE (`test_smp.dll` / `test_smp_win64.exe`): cold-start `initOnce`, re-entrant callbacks, `rbt_heap_leave`/`reenter` under concurrent GC, and `cleaner_pop_fired`. |
| **`rbt_c` rename & SMP runtime (`librbt_c.so.1`, `CSmpPal`/`CThread`/`CMmap`)** | **Built & verified (staging)** | `user/environments/posix/` -> `user/environments/c/` rename complete (`tools/rbt-posix-sdk` preserved); `librbt_c.so.1` + facades (`libc.musl-x86_64.so.1`, `libEGL.so.1`, `libGLESv2.so.2`, `libvulkan.so.1`) and `librbt_c_smp.so.1` built and verified. |
| **Live QEMU/KVM multi-vCPU runtime integration** | **Next / In progress** | Merging staged patches into the main tree and running multi-vCPU QEMU/KVM SMP smoke tests with `opt/fsc/smp-ring3` enabled for `rbt_c` and Wave 3 `rbt_nt`. |
| **WoW64 Compatibility Mode (`CS=0x23 <-> CS=0x33` + PE32 Heaven's-Gate thunks)** | **Built & verified (staging — 136/136 PASS)** | Reuses `< 4 GiB` `PML4[0]` low-VA + dual `FS_BASE` (`TEB32`)/`GS_BASE` (`TEB64`) into ONE canonical 64-bit `rbt_nt.dll` (`nt-eat-reactos/wow64`); no 32-bit F# backend required. |
