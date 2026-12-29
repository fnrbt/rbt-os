# Curing NT's Capability Model (Without Rewriting Windows Apps)

> **Status note:** This is a technically grounded blog post foundation document based directly on the current `rbt-os` repository (`master` at commit `2831330`). Throughout, it distinguishes explicitly between **what exists in the repository today**, **what is actively designed/in progress**, and **what remains on the roadmap**. No unmeasured benchmarks are claimed.

---

## 1. The Hook — Windows NT Was Half a Capability OS

People remember Windows as the poster child for ambient authority, and in practice Win32 earned that reputation. Yet the **Windows NT Executive** underneath Win32 was built on surprisingly capability-friendly bones:

- **Per-process handle tables** with explicit, checked **`ACCESS_MASK`** rights rather than raw kernel pointers or ambient file descriptors.
- **Object Manager directories** providing structured, named object namespaces (events, mutants, semaphores, sections, symbolic links, devices).
- **Job Objects** for hierarchical process/resource grouping and cascade termination.
- **Pluggable Environment Subsystems** (`IMAGE_SUBSYSTEM_*`) intended to let multiple OS personalities (Win32, POSIX, OS/2) share one Executive core over LPC ports.

Win32 *above* the NT Executive is where least privilege fell apart. By wiring every desktop process into the same set of ambient globals, Win32 turned a structured object kernel into a shared free-for-all:

| Ambient Global | How It Broke Least Privilege |
| --- | --- |
| `\BaseNamedObjects` (`Global\*`, `Local\*`) | Any process can squat, sniff, signal, or DoS another app's named events, mutexes, or sections. |
| Ambient `C:\` and UNC (`\\server\share`) | Launching a document viewer implicitly hands it authority over the user profile before a user chooses a file. |
| Global `win32k` `HWND` / window-station space | Window handles, messages, hooks, and input state collapse into a single shared ring-0 GUI subsystem. |
| In-process `GetOpenFileName` (`comdlg32`) | The file picker runs inside the untrusted app's address space, making "user intent" indistinguishable from ambient filesystem authority. |
| Global registry | Applications share mutable configuration trees (`HKLM`, `HKCU`) with broad default read/write paths. |

The thesis of `rbt-os`'s NT work is simple: **don't throw away NT's good half, and don't rewrite Windows apps.** Confine the NT Executive to ring 3, strip out its physical hardware and ambient global assumptions, and back its native abstractions (namespaces, Job Objects, devices, file dialogs, display surfaces) with revocable, monotonically attenuated `rbt-os` capabilities.

---

## 2. Putting ReactOS's NT Executive in Ring 3

Instead of reimplementing the NT Executive and Win32 from scratch in F#, `rbt-os` compiles **upstream AMD64 ReactOS** (`ntoskrnl`, `win32k`, `smss`, `csrss`, and core Win32 DLLs) into a **ring-3 `UserProcess`**.

### Key Host-Side Transforms (Grounded in `harness/nt-host/engine/`)

Every upstream patch is anchored by SHA-256 verification before transformation so drift fails loudly at build time:

1. **Zero physical memory / zero bus grants** ([`harness/nt-host/engine/build.sh`](../../harness/nt-host/engine/build.sh)):
   - `build.sh` deletes `MmCreatePhysicalMemorySection();` from ReactOS `mm/section.c`, so `\Device\PhysicalMemory` is never published.
   - Hardware `gs:` segment references in `ctxswitch.S`, `trap.S`, and `usercall_asm.S` are rewritten to `fs:`, and `mov cr8, rax` becomes `mov byte ptr fs:[0x50], al` — turning hardware IRQL into ring-3 software state.
   - `KI_USER_SHARED_DATA` is remapped to `0x8000e01000ULL`, and `RbtBindTls` binds `GS` on thread switches (`NewThread->Teb` or `Pcr`).
2. **Opaque process roots instead of physical CR3** ([`harness/nt-host/engine/roots.c`](../../harness/nt-host/engine/roots.c)):
   - `DirectoryTableBase[0]` holds an **opaque pager token**, never a physical CR3.
   - `RbtAllocateProcessRoot`, `RbtSwapProcessRoot`, and `RbtReleaseProcessRoot` issue `syscall` requests (`0x16000000u`, `0x17000000u`, `0x18000000u`) wired into `ke/amd64/thrdini.c` and `ke/amd64/stubs.c`.
   - All address-space slots and generations remain owned by `rbt-os` — the guest NT executive never touches page-table hardware.
3. **One hosted CPU, deterministic clock & no ACPI ownership** ([`harness/nt-host/engine/boot.c`](../../harness/nt-host/engine/boot.c)):
   - ReactOS runs its `System` thread inside one hosted CPU. `desktop_ticks` delivers `CLOCK_LEVEL` timer interrupts via `KeRaiseIrql` / `KeUpdateSystemTime` / `KeLowerIrql` at the desktop pump's safe point rather than inside page-grant transactions.
   - Machine power and ACPI remain exclusively with `rbt-os`.
4. **Private VADs and immutable image catalog** ([`harness/nt-host/engine/child.c`](../../harness/nt-host/engine/child.c)):
   - `RBT_CLIENT_BASE` sits at `0x8000000000ULL`.
   - Private PEB/TEB VADs keep their section backing separate from `ControlArea` (preventing unintended cross-process sharing).
   - Boot images use fixed W^X views; section references, live VADs, and temporary IAT protection stay strictly per-process.
5. **No `explorer.exe`, minimal document volume, and shell-free `comdlg32`**:
   - There is **zero `explorer.exe`**. Session startup uses `rbtlogon.exe` ([`harness/nt-host/engine/logon.c`](../../harness/nt-host/engine/logon.c)).
   - [`harness/nt-host/engine/documents.c`](../../harness/nt-host/engine/documents.c) exposes a private flat `D:` volume (`DOC_COUNT = 4`, `DOC_BYTES = 2 * PAGE_SIZE` = 8 KiB each) backed by the instance's `DEFAULT` hive (or RAM without a disk grant) with **no execution, no writable mappings, no subdirectories, and no underlying device access**.
   - [`harness/nt-host/engine/dialogs.sh`](../../harness/nt-host/engine/dialogs.sh) patches SHA-256-verified ReactOS `comdlg32` (`filedlg.c` and `filedlg31.c`) so single-file Open/Save dialogs work without an out-of-process Explorer shell while keeping the Explorer child template and hook ABI intact.
6. **Zero-copy sharing of immutable code**:
   - Read-only code and assets can be exposed via immutable `Blob/1` capabilities (already used in `user/packages/packages.fs`, `services/storage/vfs_scope.fs`, `lib/graphics/fonts.fs`, and `services/virtualization/hv_boot.fs`), kernel `FrozenBuf` views, and zero-copy `Shm/1` regions ([`os/shm.fs`](../../os/shm.fs)).
   - *Repo note:* As of commit `2831330`, checked-in `nt_image.fs` and `win_image.fs` were removed; NT/Win images are packaged as `RBP2` bundles loaded via `fw_cfg`.

### A Pure-OS Kernel With Zero NT Code

As of commit `12cef33` ("Slim `os/files.txt` to pure-OS kernel and split desktop/probes manifests"):

- **[`os/files.txt`](../../os/files.txt) contains exactly 195 non-comment pure-OS entries** — with **ZERO NT code inside the kernel**.
- All NT compatibility modules (`user/nt/nt_session.fs`, `user/nt/nt_services.fs`, `user/nt/nt_vfs_bridge.fs`, `user/nt/nt_cap_bridge.fs`, etc.) live cleanly out of the core kernel manifest (currently listed in [`os/files_desktop.txt`](../../os/files_desktop.txt)).

---

## 3. The Two-Level Cure (Why You Don't Have to Choose)

A classic OS dilemma forces you to pick between **lightweight compatibility inside one kernel** (fast, shared blast radius) and **heavyweight sandboxing per app** (strong isolation, slow VM boot). Putting the NT Executive in ring 3 unlocks **both** levels at once.

### Model A — Capability Symbiosis Inside ONE NT Executive (`NtCapBridge`)

Implemented today in [`user/nt/nt_cap_bridge.fs`](../../user/nt/nt_cap_bridge.fs) (note: [`docs/nt-capability-symbiosis.md`](../nt-capability-symbiosis.md) still links the pre-split path `os/nt_cap_bridge.fs`) and verified by `scripts/test_nt_caps.fsx` (`dotnet fsi --define:HOST_TEST`), `NtCapBridge` binds every NT session (`CapSession`) strictly to `rbt-os` capabilities with zero global mutable state:

1. **Private per-session `\BaseNamedObjects` + explicit `SharedEventGrant`:**
   - Every `CapSession` gets a private `NtObjects.Directory` (`Namespace`). Sibling sessions attempting to open each other's named events see `STATUS_OBJECT_NAME_NOT_FOUND`.
   - Cross-namespace sharing requires the `Launcher` to explicitly mint a revocable, monotonically attenuated `SharedEventGrant` (`createSharedEventGrant`, `attenuateSharedEventGrant`, `mountSharedEvent`). Revoking the grant or its core (`revokeSharedEventGrant` / `revokeSharedEventCore`) immediately cuts off open handles.
2. **Nested NT Job Objects backed by `UserProcess.Domain`:**
   - `createJob` and `createNestedJob` carve real page, session, and thread budgets directly from `UserProcess.Domain`.
   - `terminateJob` performs atomic cascade teardown across nested child jobs and assigned `CapSession`s, calls `UserProcess.revokeDomain`, and restores **100% of carved budgets**.
3. **Deny-by-default virtual capability devices (`\Device\RbtCap\*`) over `CapRpc`:**
   - Ungranted device names return `STATUS_ACCESS_DENIED`; non-`RbtCap` paths such as `\Device\PhysicalMemory` fail with `STATUS_OBJECT_NAME_INVALID`.
   - Granted handles (`DeviceGrant` with per-grant IOCTL allowlists and monotonic attenuation) route `openDevice` / `ioControl` into `CapRpc`-style service handlers — including `fontsService` (`Fonts/1`), `packagesService` (`Packages/1`), and `clipboardService` (`Clipboard/1`).
   - Crucially, this removes the need to write WDM kernel drivers to expose host services.
4. **Powerbox `comdlg32` injecting single-file `VfsScope` grants:**
   - Apps launch with zero ambient `C:\` mount.
   - `powerboxOpenFile` and `powerboxSaveFile` validate paths via `NtVfsBridge.normalizeNtPath` and mount *only* the chosen file alias (e.g., `\??\Powerbox\report.txt`) backed by a `VfsScope.Grant`.
   - Sibling files, parent directories, `C:\`, UNC paths, and Alternate Data Streams (`:`) are rejected with `STATUS_ACCESS_DENIED` or `STATUS_OBJECT_NAME_INVALID`.
   - Revoking either the `FileGrant` or its parent `VfsScope.Grant` immediately terminates access on **already-open handles**.
   - *Active extension:* Exposing this mechanism through a dedicated `\Device\RbtPowerbox` endpoint wired directly to live ring-3 Win32 `comdlg32` is an active follow-up / roadmap item beyond the `NtCapBridge` model in `user/nt/nt_cap_bridge.fs`.
5. **Disjoint generation-tagged handle spaces:**
   - Cross-type handle confusion and use-after-close aliasing are prevented structurally by separating token bands:
     - `0x00000001` – `0x6FFFFFFF`: `NtObjects` local named events
     - `0x52000001` – `0x52FFFFFF`: `\Device\RbtCap\*` virtual capability devices
     - `0x53000001` – `0x53FFFFFF`: Powerbox `VfsScope` single-file handles
     - `0x54000001` – `0x54FFFFFF`: Explicitly mounted `SharedEventGrant` handles
     - `0x70000000`: `NtSession` supplied section token
     - `0x71000001` – `0x71FFFFFF`: `NtDispatchPort` mutant/semaphore handles
6. **Isolated Window Stations / Display Surfaces:**
   - *Today:* `rbt-os` isolates native/foreign surfaces via `RawSurface` over caller-supplied `GpuPort` grants (see `user/components/foreign_app.fs`, `services/virtualization/hv_vmm.fs`), while `harness/nt-host/engine/video.c` maps the ReactOS display framebuffer into session space without touching host hardware.
   - *New (`NtRootlessSurface`, `user/nt/NtRootlessSurface.fs`):* Exposes an explicit `NtRootless/1` `CapRpc` capability backed by per-window `SurfaceBacking` (`Surface/1` + `Shm/1`), enforcing per-session `HWND` isolation, owner-relative popups, mandatory trust borders, and atomic cascade teardown inside `SystemNtSvc`.

#### Rootless Win32: Skipping the Wine-on-Wayland Impedance Mismatch

Running Windows apps rootlessly on Linux via Wine-on-Wayland fights a thick translation impedance mismatch: two window managers disagree on coordinate spaces, popup grabs, decorations, and global `HWND` lifetimes, because Wayland deliberately withholds global screen coordinates while X11/Win32 expect shared desktop positioning.

Because `rbt-os` owns **both** the ring-3 ReactOS `win32k` executive and the host compositor surface protocol, it skips that layer entirely:

- **`win32k` redirected-`SURFOBJ` backend (`vis.c` / `windc.c` / `winpos.c` / `window.c` + `rootless.c`):** Each top-level window, dialog, or popup gets its own redirected `SURFOBJ` backing surface instead of flattening every client into one shared desktop framebuffer. Geometry, visibility, dirty rectangles, and destruction events emit directly out of `win32k` with the owning session's `HWND`.
- **`NtRootlessSurface` (`Surface/1` + `Shm/1`) bridge ([`user/nt/NtRootlessSurface.fs`](../../user/nt/NtRootlessSurface.fs)):** Maps each redirected surface to a monotonic, non-reused, generation-tagged `SurfaceId` backed by an abstract `SurfaceBacking` (`Alloc` / `Present` / `Resize` / `Destroy`). Every operation (`createPopup`, `present`, `configure`, `setVisible`, `lookupByHwnd`, `requestClose`, `pollInput`, `deliverInput`, `destroyWindow`) strictly enforces matching `SessionId` — cross-session access fails closed with `STATUS_ACCESS_DENIED`, and two sessions may even hold identical `HWND` values without colliding.
- **Owner-relative popups without coordinate leaks:** `createPopup` accepts `(sessionId, hwnd, ownerSurfaceId, relX, relY, w, h)`, verifies the owner is active and belongs to the *same* session, and computes display-clamped screen coordinates `(owner.ScreenX + relX, owner.ScreenY + relY)` using overflow-safe 64-bit arithmetic. Sibling sessions never learn each other's window positions, and destroying an owner atomically cascades to every owned popup/dialog (`destroyWindow` and `destroySessionWindows` on `terminateApp`, `killEphemeral`, and `resetSystem`), destroying each backing handle exactly once.
- **CSD + mandatory trust border:** Apps draw client-side window chrome inside their own redirected `SURFOBJ`, while the compositor unconditionally enforces a non-spoofable trust marking (`ForceBorder = true`): **`SYSTEM NT`** (`0x2E7CF6u`) for shared System NT windows and **`EPHEMERAL NT`** (`0xF59E0Bu`) for disposable Ephemeral NT compartments.
- **Exact symmetry with `hv_wayland.fs`:** Just as [`services/virtualization/hv_wayland.fs`](../../services/virtualization/hv_wayland.fs) translates Linux guest `wl_surface` / `xdg_toplevel` / `xdg_popup` commits (with `zxdg_decoration_manager_v1` and `ForceSsd`) into bounded, per-client compositor surfaces with zero global mutable state and strict `RWL1` validation, `NtRootlessSurface` translates Win32 `win32k` redirected surfaces into bounded (`maxWindows = 64`, `maxInputQueue = 32`), fail-closed `NtRootless/1` `CapRpc` surfaces — zero ambient window station, zero shared `HWND` space, and zero extra translation daemon.

#### How Model A Compares

| Dimension | Stock ReactOS (NT 5.2) | Windows 11 AppContainer | `rbt-os` `NtCapBridge` (Model A) |
| --- | --- | --- | --- |
| Where `win32k` runs | Ring 0 (shared) | Ring 0 (shared across all apps) | Ring 3 `UserProcess` |
| `\BaseNamedObjects` | Global ambient | Package SID-scoped ACLs (still global kernel namespace) | Private per-session `NtObjects.Directory` + explicit `SharedEventGrant` |
| Filesystem authority | Ambient `C:\` | Brokered ACLs + capabilities | Zero ambient `C:\`; Powerbox single-file `VfsScope.Grant` (`\??\Powerbox\*`) |
| Live handle revocation | No | No (ACLs checked mainly at open) | Yes — revoking `FileGrant`, `VfsScope.Grant`, `DeviceGrant`, or `SharedEventGrant` fails the next op with `STATUS_ACCESS_DENIED` |
| Device / driver surface | Global `\Device\*` + WDM | Restricted device interfaces + WDM | Deny-by-default `\Device\RbtCap\*` over `CapRpc`; zero WDM drivers |
| Job / budget cleanup | Best-effort NT Job Objects | Job Objects / silos (kernel-global) | Nested `JobObject` backed directly by `UserProcess.Domain` with 100% budget restoration |

### Model B — Ephemeral / Compartment NT

Model A protects *well-behaved and moderately untrusted* apps inside a shared ring-3 NT executive at minimal overhead. **Model B** handles the hostile `.exe` you do not trust even with the `win32k.sys` attack surface:

- Spin up a **dedicated ring-3 NT executive per untrusted `.exe`** (or per task compartment), inside its own `UserProcess.Domain`.
- Immutable read-only executable and DLL pages are shared via `Blob/1` / `FrozenBuf` / `Shm/1`, avoiding duplicate copies of ReactOS system binaries in RAM.
- Because the entire `ntoskrnl` + `win32k` + `csrss` stack lives in ring 3 with zero physical memory or bus grants, **even a `win32k.sys` 0-day is trapped inside one `UserProcess.Domain`** — yielding Windows Sandbox-grade containment **with zero VM boot**.
- When the user closes the window, `UserProcess.revokeDomain` reclaims the entire executive, its child processes, its registry hive overlay, and all open grants deterministically.

> **Important status note:** `rbt-os` already supports running ReactOS's NT executive in ring 3 via opaque pager tokens (`RbtSwapProcessRoot`) and already has `Blob/1` and `Shm/1` primitives in `os/`. Automatic per-`.exe` Ephemeral NT orchestration via a unified `SystemNtSvc` launcher (with shared read-only `Shm/1` code pages and `Surface/1` isolation) is **design / in-progress work**, not yet a shipping desktop command on `master`.

---

## 4. The Principle of Symmetry — System Linux vs System NT

In [`user/linux/LinuxCompartments.fs`](../../user/linux/LinuxCompartments.fs) (see also [`docs/linux-compartments-and-flatpak.md`](../linux-compartments-and-flatpak.md)), `rbt-os` manages foreign Linux workloads with three modes — **System Linux** (internally `CoKernel` mode, renamed in UI labels in commit `6440422`), **Persistent Linux**, and **Ephemeral Linux** (volatile `HvCow` overlay auto-wiped on stop).

NT should obey the **exact same symmetry** — just executed in ring 3 via `UserProcess` instead of hardware VMX:

| Dimension | Native `rbt-os` Apps | System Linux / Ephemeral Linux | System NT / Ephemeral NT *(Target Design)* |
| --- | --- | --- | --- |
| **Execution boundary** | Ring-0 `TrustedManagedRbo` (`.rbo`) or ring-3 `UserProcess` | Hardware VM (`os/vmx.fs` / `services/virtualization/hv_*.fs`) | Ring-3 `UserProcess` (`RbtSwapProcessRoot`, zero VM boot) |
| **Shared service tier** | `AppManager/1` + `Packages/1` | **System Linux** (`CoKernel` mode, immutable root, Podman + Flatpak only) | **System NT** (`SystemNtSvc` — *in progress/roadmap*, shared ring-3 executive + `NtCapBridge`) |
| **Disposable tier** | Ephemeral `Profile` + RAM `BlockLease` | **Ephemeral Linux** (dedicated VM + volatile `HvCow` overlay wiped on stop) | **Ephemeral NT** (dedicated ring-3 NT executive per `.exe`, wiped on domain revoke) |
| **Persistent tier** | Durable `BlockPool` + `VfsScope` leases | **Persistent Linux** (dedicated VM + `disk:<id>`) | **Persistent NT** (dedicated ring-3 executive + `DEFAULT` hive / `VfsScope` lease) |
| **Immutable code sharing** | `Packages/1` (`Blob/1` + `FrozenBuf`) | Read-only `/nix/store` `ClosureRoMount` via `virtio-fs` | Read-only ReactOS DLL/EXE bundles (`RBP2` / `Blob/1` / `FrozenBuf` / `Shm/1`) |
| **Display boundary** | `GpuPort` / `RawSurface` | `VsockWaylandTransport` (`RWL1` 12-byte framing, `ForceSsd = true`) | `GpuPort` / `RawSurface` today; `Surface/1` over `Shm/1` roadmap |
| **Special kernel privilege required?** | None | None (any domain with VM cap can host its own System Linux) | **None** — stateless, unprivileged service |

```mermaid
flowchart TD
    Core["rbt-os Capability Core (Pure OS: 195 entries in os/files.txt)"]
    Core --> Native["Native rbt-os Apps (Packages/1, CapRpc, GpuPort)"]
    Core --> LinuxTier["Linux Subsystem (VMX / HvCow)"]
    Core --> NtTier["NT Subsystem (Ring-3 UserProcess)"]

    LinuxTier --> SysLinux["System Linux (CoKernel: Podman + Flatpak only)"]
    LinuxTier --> EphLinux["Ephemeral Linux (Dedicated VM + volatile HvCow)"]

    NtTier --> SysNt["System NT (Shared Executive + NtCapBridge)"]
    NtTier --> EphNt["Ephemeral NT (Per-.exe Executive + Domain Revoke)"]

    SysNt --> ModelA["Model A: Private Namespace, Job/Domain, RbtCap, Powerbox"]
    EphNt --> ModelB["Model B: Shared RO Blob/1 + Shm/1, Zero-VM Win32k Containment"]
```

### Why System NT Is a Stateless, Unprivileged Service

Just like **System Linux** is *not* kernel-privileged (any domain holding a VM capability can host its own `LinuxRun/1` service implementing the same interface), **System NT** needs **zero special kernel privileges**:

- It holds no `\Device\PhysicalMemory`, no PCI/bus grants, no raw disk ownership, and no global object table.
- **Generic child-`UserProcess` address-space sub-division is not an NT privilege.** An NT executive allocating opaque child roots (`RbtAllocateProcessRoot` / `RbtSwapProcessRoot`) is strictly sub-dividing memory and process budgets **already carved from its own `UserProcess.Domain`**. It can never grant a child process more memory, threads, files, devices, or display authority than the executive itself holds.
- That makes running *multiple* independent System NT or Ephemeral NT services side-by-side completely natural — each one is just an ordinary unprivileged user-space citizen.

---

## 5. Reviving NT Environment Subsystems in Ring 3

Original Windows NT designed `IMAGE_SUBSYSTEM_*` so multiple personality servers (Win32, POSIX, OS/2) could share one Executive kernel, Object Manager, VM manager, and LPC transport. In practice only Win32 survived, and `win32k.sys` pulled the GUI into ring 0.

`rbt-os` can revive NT's clean multi-subsystem design strictly in ring 3, sharing one `NtCapBridge` executive and `JobObject` hierarchy:

1. **`IMAGE_SUBSYSTEM_WINDOWS_GUI` (`2`) / `WINDOWS_CUI` (`3`):** attaches the Win32 DLL closure (`ntdll`, `kernel32`, `user32`/`gdi32`), Powerbox `comdlg32` shim, and an isolated display grant (`RawSurface` today, `Surface/1` roadmap).
2. **`IMAGE_SUBSYSTEM_NATIVE` (`1`):** launches headless/console workers directly into ring 3 with only `ntdll`, a private `NtCapBridge.Namespace`, explicit `\Device\RbtCap\*` mounts, and optional Powerbox or pipe grants — **zero `win32k.sys`, zero `csrss.exe`, zero registry hive**.
3. **Shared `JobObject` / `UserProcess.Domain` accounting:** a GUI app spawning a headless Native worker creates a nested child job (`createNestedJob`) carved strictly from the parent's `UserProcess.Domain`. Closing the GUI app runs `terminateJob`, atomically reaping every worker and revoking every grant.
4. **Explicit cross-subsystem IPC:** instead of global ALPC ports or `\BaseNamedObjects\Global\*`, the launcher mounts an attenuated `SharedEventGrant` (and optional `\Device\RbtCap\<peer>` `CapRpc` device) into both sessions. Neither subsystem can discover unrelated peers.

---

## 6. Empirical Reality Check & Roadmap

All gap numbers below come directly from the pure-Python PE32+ import/export survey in [`docs/nt-capability-symbiosis.md`](../nt-capability-symbiosis.md) over the locally built ReactOS AMD64 PE32+ tree (`.cache/ntapps.MzM2qSqN/engine-amd64/out/`), compared against [`user/nt/ntdll.def`](../../user/nt/ntdll.def).

### Measured ReactOS AMD64 PE32+ Gap

- **`user/nt/ntdll.def` exports:** `33` symbols (`23` `Nt*` + `10` `Rtl*`)
- **Built ReactOS `ntdll.dll` exports:** `1,372` real (`0` forwarded)
- **Union of `ntdll.dll` imports across 24 core ReactOS DLLs:** `494` unique symbols
- **Missing from `user/nt/ntdll.def`:** **`467` unique symbols**
- **Win32k service table (`w32ksvc64.h`):** **`743` syscall slots**

Top missing `ntdll.dll` import categories (`467` total):

| Category | Count | Key Examples |
| --- | ---: | --- |
| Rtl / Heap / Ldr / CSR / Other | 258 | `CsrClientCallServer`, `RtlAllocateHeap`, `LdrLoadDll`, `DbgPrint` |
| Security / Token / ACL | 44 | `NtOpenProcessToken`, `NtQueryInformationToken`, `NtAdjustPrivilegesToken` |
| Job / Process / Thread | 43 | `NtCreateJobObject`, `NtAssignProcessToJobObject`, `NtTerminateJobObject`, `NtQueryInformationJobObject` |
| File / IO / Volume | 23 | `NtCreateFile`, `NtOpenFile`, `NtReadFile`, `NtWriteFile`, `NtQueryDirectoryFile`, `NtSetInformationFile` |
| Object / Dir / Symlink / Namespace | 21 | `NtCreateDirectoryObject`, `NtOpenDirectoryObject`, `NtOpenSymbolicLinkObject` |
| Debug / Exception / Context / ActCtx | 20 | `RtlActivateActivationContext`, `NtRaiseHardError`, `DbgUiContinue` |
| Sync (Event / Mutant / Sem / Timer / Keyed) | 19 | `NtCreateTimer`, `NtCreateKeyedEvent`, `NtOpenMutant`, `NtOpenSemaphore` |
| Registry (Key / Value) | 18 | `NtCreateKey`, `NtOpenKey`, `NtQueryValueKey`, `NtSetValueKey` |
| VM / Section | 16 | `NtQueryVirtualMemory`, `NtReadVirtualMemory`, `NtOpenSection`, `NtQuerySection` |
| DeviceIoControl / FSCTL | 3 | `NtDeviceIoControlFile`, `NtFsControlFile`, `NtCancelIoFile` |
| LPC / ALPC / Port | 2 | `NtConnectPort`, `NtRequestWaitReplyPort` |

### Measured Core ReactOS Executables

| Executable | Subsystem | Size | Static Imports | Key Surface |
| --- | --- | ---: | ---: | --- |
| `smss.exe` | 1 (Native) | 285 KB | 99 | `ntdll.dll` only (`42` `Nt*` syscalls) |
| `csrss.exe` | 1 (Native) | 25 KB | 9 | `ntdll.dll` (`8`), `csrsrv.dll` (`1`) |
| `rbtlogon.exe` | 2 (Win32) | 28 KB | 33 | `user32` (`21`), `kernel32` (`7`), `ntdll` (`4`), `gdi32` (`1`) |
| `filebrowser.exe` | 2 (Win32) | 133 KB | 57 | `msvcrt` (`27`), `kernel32` (`26`), `browseui` (`2`), `shell32` (`2`) |
| `calc.exe` | 2 (Win32) | 766 KB | 160 | `user32` (`58`), `msvcrt` (`56`), `kernel32` (`36`), `advapi32` (`5`) |
| `clipbrd.exe` | 2 (Win32) | 344 KB | 180 | `user32` (`70`), `kernel32` (`44`), `msvcrt` (`37`), `gdi32` (`23`), `comdlg32` (`2`) |
| `fifteen.exe` | 2 (Win32) | 183 KB | 185 | `msvcrt` (`62`), `user32` (`60`), `gdi32` (`31`), `kernel32` (`28`), `comdlg32` (`3`) |
| `notepad.exe` | 2 (Win32) | 557 KB | 192 | `kernel32` (`57`), `user32` (`57`), `msvcrt` (`41`), `gdi32` (`16`), `comdlg32` (`8`), `advapi32` (`6`) |

### What Exists Today vs. In Progress vs. Roadmap

| Status | Item |
| --- | --- |
| **In repo today** | Pure-OS `os/files.txt` (`195` non-comment entries, zero NT code in kernel); `RBP2` NT/Win bundles loaded via `fw_cfg` (commit `2831330`); ring-3 ReactOS AMD64 executive (`harness/nt-host/engine/`) with opaque pager tokens (`RbtSwapProcessRoot`), no `\Device\PhysicalMemory`, no `explorer.exe`, private flat `D:` volume (`documents.c`), and shell-free `comdlg32` (`dialogs.sh`). |
| **In repo today** | Small ReactOS Win32 app set present in the built tree and/or harness configs: `calc.exe`, `notepad.exe`, `clipbrd.exe`, `fifteen.exe` (launched in `harness/nt-host/engine/logon.c`), `filebrowser.exe` (in built ReactOS tree / gap audit), and `charmap.exe` (listed in `user/nt/modules/desktop.py`). |
| **In repo today** | `NtCapBridge` (`user/nt/nt_cap_bridge.fs`) implementing all four Model A symbiosis invariants (private namespaces + `SharedEventGrant`, `UserProcess.Domain`-backed nested Job Objects, deny-by-default `\Device\RbtCap\*`, and Powerbox `\??\Powerbox\*` single-file `VfsScope.Grant` injection) verified by `scripts/test_nt_caps.fsx` (`dotnet fsi --define:HOST_TEST`). |
| **In progress / design** | Unified **`SystemNtSvc`** orchestrator (symmetric to `LinuxCompartments` / System Linux) and live ring-3 **`\Device\RbtCap` / `\Device\RbtPowerbox`** interjection wiring. |
| **Roadmap** | `Surface/1` `CapRpc` display abstraction over `Shm/1`; zero-VM automatic **Ephemeral NT** per-`.exe` launch with shared read-only `Blob/1`/`Shm/1` code pages; closing the highest-leverage NT syscall gaps (`Nt*File`, `NtDeviceIoControlFile`, `NtFsControlFile`, `Nt*JobObject`, namespace lookup syscalls). |

### Path to Larger Win32 Apps

Note: third-party binaries for `7-Zip`, `SumatraPDF`, `Notepad++`, and `PuTTY` are **not** on disk in this workspace to parse directly; requirements reflect their standard Win32 API surfaces layered onto the measured ReactOS DLL gaps above:

- **`mspaint` / `wordpad`** *(next ReactOS-native milestones):* exercise richer `gdi32`, `comdlg32` (Powerbox open/save), `comctl32` toolbars/status bars, and font rendering on top of the existing ReactOS executive.
- **`7-Zip` (`7z.exe` / `7zFM.exe`):** `Nt*File` + `NtQueryDirectoryFile` + `NtSetInformationFile`, file-backed sections, multi-thread TLS, `NtCreateJobObject`, `comctl32` v6 (`ListView`, `ToolBar`, `ImageList`, `ProgressBar`), `shell32`, and `ole32` (`IStream`).
- **`SumatraPDF`:** read-only file-backed `NtCreateSection`/`NtMapViewOfSection`, `NtWaitForMultipleObjects`, `gdi32` DIB sections + `msimg32` `AlphaBlend`, `usp10`/FreeType metrics, and Powerbox open/save/print.
- **`PuTTY`:** `NtDeviceIoControlFile` routed to a capability-granted `\Device\RbtCap\Net` (or `ws2_32.dll` shim), `NtCreateTimer`/`NtCancelTimer`, explicit `SharedEventGrant` / `\Device\RbtCap\SshAgent` replacing global Pageant named pipes, CSPRNG capability, and scoped `VfsScope` config replacing registry session storage.

*(Key leverage insight: wiring `NtDeviceIoControlFile` into `NtCapBridge` unlocks virtualized capability devices without writing a single WDM kernel driver.)*

---

## 7. Suggested Demo & Video Beats

For the final published article, five short, reproducible visual beats will carry the entire thesis without hand-waving:

1. **Beat 1 — "Zero NT in the Kernel":** Side-by-side terminal split showing `os/files.txt` (195 pure-OS entries, zero NT files) and the SHA-256-verified `sed` line in `harness/nt-host/engine/build.sh` deleting `MmCreatePhysicalMemorySection()`, then booting ReactOS `calc.exe`, `notepad.exe`, `clipbrd.exe`, and `fifteen.exe` inside ring 3 with zero `explorer.exe`.
2. **Beat 2 — "Live Revocation on an Open Handle":** Run `scripts/test_nt_caps.fsx` (or a live Powerbox `notepad.exe` demo once `\Device\RbtPowerbox` lands): open a single granted file via `\??\Powerbox\report.txt`, attempt to read a sibling file (`STATUS_ACCESS_DENIED`), then revoke the `VfsScope.Grant` **while the handle is still open** and show the very next read fail immediately.
3. **Beat 3 — "Namespace Isolation & Nested Job Cascade":** Show two `CapSession`s trying to open each other's `\BaseNamedObjects` event (`STATUS_OBJECT_NAME_NOT_FOUND`), mount an attenuated `SharedEventGrant`, then call `terminateJob` on a parent Job Object and display the exact `UserProcess.Domain` budget returning to 100%.
4. **Beat 4 — "System Linux Next to System NT":** Side-by-side desktop shot showing a **System Linux** / **Ephemeral Linux** window (forced SSD badge from `rbt-composit`) next to a ring-3 NT window — highlighting the identical symmetry (stateless, unprivileged service, disposable tier, immutable read-only code sharing).
5. **Beat 5 — "The Honest Gap Board":** Put the measured `ntdll.def` (`33` vs `494` imports, `467` missing, `743` `w32ksvc64` slots) on screen as a concrete engineering checklist leading toward `mspaint`, `wordpad`, `7-Zip`, `SumatraPDF`, and `PuTTY` — ending on why `NtDeviceIoControlFile` + `Nt*JobObject` + Powerbox `comdlg32` give the biggest security-per-syscall payoff.

---

## 8. Live KVM Proof (Tear-Free Rootless Win32 with Native `wm2` SSD)

Verified live on `vst` KVM (`257286074d1bcf1a2cd2/BOOTX64.EFI` + rebuilt `engine.pages`, 13,380 pages, 42s, `scripts/record_rootless_nt_demo.py`, 145 frames, `-fw_cfg name=opt/fsc/engine-rootless,string=1`):

- **Both isolated ring-3 NT executives (`mode=10` and `mode=11`) passed:**
  - `RBT CapSymbiosis: PASS (RbtCap + Powerbox + LiveRevoke + DomainNS)`
  - `RBT Rootless: PASS (2 toplevels + popup + zero bleed + resize + destroy)`
- **Native `wm2` Server-Side Decorations (zero Win32 titlebar chrome, zero container boxes):**
  - `win32k` computes each top-level `WS_CAPTION` window's outer border + caption height from ReactOS's own `nonclient.c` metrics (`SM_CXFRAME`/`SM_CYFRAME`, `SM_CXDLGFRAME`/`SM_CYDLGFRAME`, `SM_CXBORDER`/`SM_CYBORDER`, `SM_CYCAPTION`/`SM_CYSMCAPTION`), cropping off the Win32 border and titlebar while keeping menu bars (`Edit View Help`) flush at the top of the native `wm2` SSD window (`652x492 -> 644x464`, `260x253 -> 254x227`).
  - Live `Wnd->strName` titles propagate over `RLF2` and `COMP_SURF_SET_TITLE` so `wm2` SSD vertical tabs display real Win32 titles (`ReactOS Editor`, `Calculator`).
  - Popup menus (`Role == POPUP`) stay undecorated (`COMP_F_OPAQUE | COMP_F_NO_FOCUS`) and track their owner surface via `q.Pad = ownerCompSid` in `services/graphics/gpu_comp.fs`.
- **Tear-free double-buffered commits (`RLF2`):**
  - Each `RBT_ROOTLESS_WINDOW` maintains a `CommittedBits` front buffer allocated via `MmCreateSection` + `MmMapViewInSystemSpace` (the dedicated 4 MiB SystemView, avoiding pressure on the 16 MiB SessionView shared with `video.c` and `BMF_KMSECTION` window backings), falling back to `EngAllocSectionMem` -> `PagedPool` -> graceful single-buffered mode if exhausted. It updates atomically under `RbtRootlessLock()` at paint completion (`RbtRootlessMarkDirty`) and `CREATE`/`RESIZE`, incrementing `CommitSeq`.
  - `RbtRootlessPackFrame` reads exclusively from `CommittedBits`, and `lib/graphics/raw_surface.fs` skips `COMP_SURF_PRESENT` whenever `CommitSeq` is unchanged.
  - Native `wm2` SSD drags execute entirely inside `rbt-composit` without Win32 round-trips (20 smooth viewport updates dragging `Calculator` `42.` from `(103, 103)` across bare desktop to `(678, 542)`).
- **Screen-space visibility clipping fix (zero menu/window edge clipping):**
  - `VIS_ComputeVisibleRegion` (`vis.c`) now stays strictly in screen coordinates (only stopping before sibling top-levels above `RootlessTop`), so `winpos.c`'s intersection with screen-space `Window->hrgnUpdate` never clips non-zero-origin windows or popup menus. `DceUpdateVisRgn` (`windc.c`) shifts `RgnVisible` into surface-local coordinates exactly once immediately before `GdiSelectVisRgn`.
- **Live capture (`wm2-rootless-nt-demo.mp4`, 145 frames, `CREATE=12 VIEWPORTS=26`):**
  - Domain 0: `ReactOS Editor` (`"Native wm2 SSD rootless Win32!"`), `Calculator` (`42.`, dragged via its `wm2` SSD vertical tab onto open gray desktop), `*Untitled - Notepad` (`sid=1538`, `768x576 @(23,23)`, `"Tear-free wm2 SSD!"` with complete unclipped right scrollbar and bottom status bar `Line 1, column 19 | Windows (CR + LF) | UTF-8`), and its owner-relative `File` popup menu (`sid=1795`, `167x160 @(27,65) owner=1538`, fully painted edge-to-edge from `New Ctrl+N` and `New Window Ctrl+Shift+N` down to `Exit`, cleanly dismissed on `Esc`).
  - Domain 1: independent `ReactOS Editor` and `Calculator` (`1379.`) floating simultaneously with native `wm2` SSD tabs.
