# Native NT Capability Symbiosis in `rbt-os`

This document describes how `rbt-os` pairs its capability-isolated kernel primitives (`UserProcess.Domain`, `VfsScope`, `AppCaps`/`CapRpc`, `NtObjects`) with native NT/Win32 compatibility via [`os/nt_cap_bridge.fs`](../os/nt_cap_bridge.fs), reports an empirical PE import/export gap audit performed against the locally built ReactOS AMD64 tree, and outlines a concrete design for reviving **NT Environment Subsystems** on a capability-native foundation.

---

## 1. The Symbiosis Model: Taming NT Global State Pollution

The NT Executive itself is structurally surprisingly friendly to capability systems — it has per-process handle tables, explicit access masks (`ACCESS_MASK`), object directories, Job Objects, and pluggable Environment Subsystems. Classic Win32 breaks least privilege *above* the NT layer by wiring every process into shared ambient globals:

| NT/Win32 Ambient Global | Failure Mode | `rbt-os` Symbiosis Mechanism (`NtCapBridge`) |
| --- | --- | --- |
| `\BaseNamedObjects` (`Global\*`, `Local\*`) | Any app can squat, sniff, signal, or DoS another app's named events/mutexes/sections. | **Per-domain isolated `Namespace`:** every `CapSession` gets a private `NtObjects.Directory`. Sibling sessions see `STATUS_OBJECT_NAME_NOT_FOUND` unless the launcher explicitly mounts a revocable, monotonically attenuated `SharedEventGrant` into both namespaces. |
| Ambient process trees & ad-hoc resource accounting | Runaway child processes/threads leak pages, handles, and CPU after parent exit. | **NT Job Objects backed by `UserProcess.Domain`:** `createJob` / `createNestedJob` carve real memory page, session, and thread budgets from `UserProcess.Domain`. `terminateJob` performs atomic cascade teardown across nested child jobs and assigned sessions and invokes `UserProcess.revokeDomain`, restoring 100% of carved budgets. |
| Global device namespace (`\Device\*`, raw `CreateFileW`) | Unrestricted device probing / driver IOCTL surface. | **Virtual capability device (`\Device\RbtCap\<name>`):** deny-by-default. Ungranted devices fail with `STATUS_ACCESS_DENIED`; non-`RbtCap` paths (e.g. `\Device\PhysicalMemory`) fail with `STATUS_OBJECT_NAME_INVALID`. Granted handles translate `ioControl` into `CapRpc`-style service dispatch (`Fonts/1`, `Packages/1`, `Clipboard/1`) with per-grant IOCTL allowlists, monotonic attenuation, and immediate revocation. |
| Ambient `C:\`, UNC (`\\server\share`), in-process `GetOpenFileName` | Document editors inherit read/write authority over the entire user profile before a file is picked. | **Powerbox `VfsScope` single-file grant injection:** apps launch with zero ambient `C:\` mount. Trusted `powerboxOpenFile` / `powerboxSaveFile` dialogs validate paths via `NtVfsBridge.normalizeNtPath` and mount *only* the chosen file alias (e.g. `\??\Powerbox\report.txt`) backed by `VfsScope.Grant`. Sibling files, parent dirs, `C:\`, UNC, and ADS (`:`) are rejected with `STATUS_ACCESS_DENIED` or `STATUS_OBJECT_NAME_INVALID`. Revoking either the `FileGrant` or parent `VfsScope.Grant` immediately cuts off open handles. |

### Disjoint Handle Token Spaces

To eliminate cross-type handle confusion and use-after-close aliasing across subsystems, `NtCapBridge` uses disjoint generation-tagged token bands matching existing `user/nt/` conventions:

| Range | Owner |
| --- | --- |
| `0x00000001` – `0x6FFFFFFF` | `NtObjects` local named event handles |
| `0x52000001` – `0x52FFFFFF` | Virtual `\Device\RbtCap\*` capability device handles |
| `0x53000001` – `0x53FFFFFF` | Powerbox `VfsScope` single-file handles |
| `0x54000001` – `0x54FFFFFF` | Explicitly shared cross-namespace event handles |
| `0x70000000` | `NtSession` supplied section token |
| `0x71000001` – `0x71FFFFFF` | `NtDispatchPort` mutant/semaphore handles |

---

## 2. Empirical PE Import / Export Gap Survey

### Methodology & Available Binaries

Standalone third-party Windows installers/binaries for `7-Zip`, `SumatraPDF`, `Notepad++`, and `PuTTY` are **not** present on this Linux host. The workspace cache (`.cache/ntapps.MzM2qSqN/engine-amd64/out/`) contains a complete built ReactOS AMD64 PE32+ tree (`ntdll.dll`, `kernel32.dll`, `user32.dll`, `gdi32.dll`, `advapi32.dll`, `comctl32.dll`, `comdlg32.dll`, `shell32.dll`, `ws2_32.dll`, `win32k.sys`, `smss.exe`, `csrss.exe`, `calc.exe`, `notepad.exe`, `clipbrd.exe`, `filebrowser.exe`, `fifteen.exe`, `rbtlogon.exe`).

All counts below were measured directly by a pure-Python PE32+ import/export parser over those AMD64 binaries and compared against [`user/nt/ntdll.def`](../user/nt/ntdll.def).

### Measured Baseline

- **`user/nt/ntdll.def` exports:** `33` symbols (`23` `Nt*` + `10` `Rtl*`)
- **Built ReactOS `ntdll.dll` exports:** `1,372` real (`0` forwarded)
- **Union of `ntdll.dll` imports across 24 core ReactOS DLLs:** `494` unique symbols
- **Missing from `user/nt/ntdll.def`:** `467` unique symbols
- **Win32k service table (`w32ksvc64.h`):** `743` syscall slots

#### Missing `ntdll.dll` Imports by Category (467 symbols)

| Category | Count | Representative Missing Symbols |
| --- | ---: | --- |
| Rtl / Heap / Ldr / CSR / Other | 258 | `CsrClientCallServer`, `CsrClientConnectToServer`, `RtlAllocateHeap`, `LdrLoadDll`, `DbgPrint` |
| Security / Token / ACL | 44 | `NtOpenProcessToken`, `NtQueryInformationToken`, `NtAdjustPrivilegesToken`, `NtPrivilegeCheck` |
| Job / Process / Thread | 43 | `NtCreateJobObject`, `NtAssignProcessToJobObject`, `NtTerminateJobObject`, `NtQueryInformationJobObject`, `NtSetInformationJobObject`, `NtIsProcessInJob`, `NtOpenJobObject`, `NtCreateJobSet` |
| File / IO / Volume | 23 | `NtCreateFile`, `NtOpenFile`, `NtReadFile`, `NtWriteFile`, `NtQueryDirectoryFile`, `NtQueryInformationFile`, `NtSetInformationFile`, `NtFlushBuffersFile`, `NtCreateNamedPipeFile`, `NtLockFile` |
| Object / Dir / Symlink / Namespace | 21 | `NtCreateDirectoryObject`, `NtOpenDirectoryObject`, `NtQueryDirectoryObject`, `NtOpenSymbolicLinkObject`, `NtQuerySymbolicLinkObject` |
| Debug / Exception / Context / ActCtx | 20 | `RtlActivateActivationContext`, `NtRaiseHardError`, `DbgUiContinue`, `DbgUiStopDebugging` |
| Sync (Event / Mutant / Sem / Timer / Keyed) | 19 | `NtCreateTimer`, `NtCancelTimer`, `NtCreateKeyedEvent`, `NtOpenMutant`, `NtOpenSemaphore`, `NtPulseEvent` |
| Registry (Key / Value) | 18 | `NtCreateKey`, `NtOpenKey`, `NtQueryValueKey`, `NtSetValueKey`, `NtEnumerateKey`, `NtEnumerateValueKey` |
| VM / Section | 16 | `NtQueryVirtualMemory`, `NtReadVirtualMemory`, `NtOpenSection`, `NtQuerySection`, `NtFlushInstructionCache` |
| DeviceIoControl / FSCTL | 3 | `NtDeviceIoControlFile`, `NtFsControlFile`, `NtCancelIoFile` |
| LPC / ALPC / Port | 2 | `NtConnectPort`, `NtRequestWaitReplyPort` |

#### Measured Per-DLL Dependency & Gap Summary

| Binary | Real Exports | Fwd | `ntdll.dll` Imports | Missing in `ntdll.def` | Direct DLL Dependencies |
| --- | ---: | ---: | ---: | ---: | --- |
| `kernel32.dll` | 964 | 48 | 391 | 366 | `ntdll`, `ntdll_vista` |
| `advapi32.dll` | 652 | 34 | 158 | 155 | `ntdll`, `kernel32`, `rpcrt4` |
| `user32.dll` | 738 | 0 | 47 | 45 | `ntdll`, `kernel32`, `gdi32`, `advapi32`, `msvcrt` |
| `gdi32.dll` | 613 | 0 | 37 | 36 | `ntdll`, `kernel32`, `user32` |
| `imm32.dll` | 131 | 1 | 28 | — | 5 DLLs |
| `ws2_32.dll` | 128 | 0 | 9 | 9 | `ntdll`, `kernel32`, `msvcrt`, `advapi32`, `user32`, `ws2help` |
| `shell32.dll` | 270 | 37 | 11 | 9 | 10 DLLs (`shlwapi`: 182, `user32`: 201, `kernel32`: 174) |
| `comdlg32.dll` | 28 | 0 | 4 | 4 | 9 DLLs (`user32`: 111, `kernel32`: 83, `gdi32`: 30) |
| `comctl32.dll` | 110 | 0 | 1 | 1 | 8 DLLs (`user32`: 189, `kernel32`: 95, `gdi32`: 79) |

#### Measured Per-EXE Import Footprint (ReactOS AMD64)

| Executable | Subsystem | Size | Static Imports | Delay | Key DLLs / APIs |
| --- | --- | ---: | ---: | ---: | --- |
| `smss.exe` | 1 (Native) | 285 KB | 99 | 0 | `ntdll.dll` only (`42` `Nt*` syscalls) |
| `csrss.exe` | 1 (Native) | 25 KB | 9 | 0 | `ntdll.dll` (`8`), `csrsrv.dll` (`1`) |
| `rbtlogon.exe` | 2 (Win32) | 28 KB | 33 | 0 | `user32` (`21`), `kernel32` (`7`), `ntdll` (`4`), `gdi32` (`1`) |
| `filebrowser.exe` | 2 (Win32) | 133 KB | 57 | 0 | `msvcrt` (`27`), `kernel32` (`26`), `browseui` (`2`), `shell32` (`2`) |
| `calc.exe` | 2 (Win32) | 766 KB | 160 | 1 | `user32` (`58`), `msvcrt` (`56`), `kernel32` (`36`), `advapi32` (`5`, Reg\*), `shell32` (delay) |
| `clipbrd.exe` | 2 (Win32) | 344 KB | 180 | 1 | `user32` (`70`), `kernel32` (`44`), `msvcrt` (`37`), `gdi32` (`23`), `shell32` (`4`), `comdlg32` (`2`, GetOpen/SaveFileNameW) |
| `fifteen.exe` | 2 (Win32) | 183 KB | 185 | 0 | `msvcrt` (`62`), `user32` (`60`), `gdi32` (`31`), `kernel32` (`28`), `comdlg32` (`3`), `comctl32` (`1`) |
| `notepad.exe` | 2 (Win32) | 557 KB | 192 | 0 | `kernel32` (`57`), `user32` (`57`), `msvcrt` (`41`), `gdi32` (`16`), `comdlg32` (`8`), `advapi32` (`6`), `shell32` (`6`), `comctl32` (`1`) |

### Priority Gap Analysis for Bigger Real Win32 Apps

Note: the entries below for `7-Zip`, `SumatraPDF`, `Notepad++`, and `PuTTY` reflect their known Win32 API surface on top of the **measured** ReactOS DLL gaps above (those four binaries were not on disk to parse directly).

1. **7-Zip (`7z.exe` / `7zFM.exe`)**
   - **NT gaps:** `NtCreateFile`/`NtOpenFile`/`NtReadFile`/`NtWriteFile`/`NtQueryDirectoryFile`/`NtSetInformationFile` (rename, EOF, timestamps), `NtCreateSection`/`NtMapViewOfSection` (file-backed), `NtCreateThreadEx`/multi-thread TLS, `NtCreateJobObject` (optional child containment).
   - **Win32/DLL gaps:** `comctl32.dll` v6 (`ListView`, `ToolBar`, `ImageList`, `ProgressBar`), `comdlg32.dll` (Powerbox `GetOpenFileNameW`/`GetSaveFileNameW`), `shell32.dll` (`SHBrowseForFolderW`, `DragQueryFileW`, `ShellExecuteExW`), `ole32.dll` (COM `CoCreateInstance`/`IStream` for archive shell extensions).
2. **SumatraPDF**
   - **NT gaps:** File-backed read-only `NtCreateSection`/`NtMapViewOfSection` for fast PDF paging, `NtWaitForMultipleObjects` across render worker threads, `NtQueryInformationFile`.
   - **Win32/DLL gaps:** `gdi32.dll` DIB sections (`CreateDIBSection`, `StretchDIBits`, `AlphaBlend` via `msimg32.dll`), `usp10.dll`/FreeType font metrics, `comdlg32.dll` (Powerbox open/save/print), `winspool.drv` (or stubbed print dialog), `uxtheme.dll`, `shlwapi.dll`.
3. **Notepad++**
   - **NT gaps:** `NtNotifyChangeDirectoryFile` (external file-change detection), full `NtQueryDirectoryFile`, registry hive R/O or virtualized XML config via `VfsScope`, `NtCreateMutant` (single-instance check — MUST stay per-domain isolated!).
   - **Win32/DLL gaps:** `comctl32.dll` v6 (`TabControl`, `TreeView`, `ReBar`, `Toolbar`, `StatusBar`, `Tooltip`), `imm32.dll` (IME input composition), `ole32.dll`/`oleaut32.dll` (drag-drop `IDropTarget`, clipboard `IDataObject`), `msimg32.dll`, `uxtheme.dll`, `version.dll`.
4. **PuTTY**
   - **NT gaps:** `NtDeviceIoControlFile` (routed to a capability-granted `\Device\RbtCap\Net` or Winsock shim), `NtCreateTimer`/`NtCancelTimer`, `NtCreateNamedPipeFile` (Pageant IPC — ideally replaced by explicit mounted `SharedEventGrant` + `\Device\RbtCap\SshAgent`), `BCryptGenRandom`/`CryptGenRandom` CSPRNG backed by kernel entropy capability.
   - **Win32/DLL gaps:** `ws2_32.dll` (`WSAStartup`, `getaddrinfo`, `socket`, `connect`, `send`, `recv`, `select`/`WSAAsyncSelect`), `advapi32.dll` (Registry session storage -> scoped `VfsScope` config), `crypt32.dll`/`bcrypt.dll`, `winmm.dll` (bell), `imm32.dll`.

**Key takeaway from the survey:** The top high-leverage NT additions are (a) the 13 `Nt*File` / `NtDeviceIoControlFile` / `NtFsControlFile` syscalls routed through `NtCapBridge` + `NtVfsBridge`, (b) the 8 `Nt*JobObject` syscalls wired directly to `NtCapBridge` + `UserProcess.Domain`, (c) the 5 directory/symlink lookup syscalls scoped strictly to per-domain `Namespace`s, and (d) Powerbox shims for `comdlg32.dll` (`GetOpenFileNameW`/`GetSaveFileNameW`). Notice that **`NtDeviceIoControlFile` alone unlocks virtualized capability devices without needing WDM kernel drivers**!

---

## 3. Concrete Design: Reviving NT Environment Subsystems

Original Windows NT designed `IMAGE_SUBSYSTEM_*` so multiple personality servers (Win32, POSIX, OS/2) could share one Executive kernel, Object Manager, Virtual Memory, and LPC transport. In practice only Win32 survived, and `win32k.sys` swallowed the GUI into ring 0.

`rbt-os` can revive the **clean NT Environment Subsystem architecture** while keeping **every subsystem strictly in ring 3** and **sharing the exact same `UserProcess.Domain` budgets and isolated `NtCapBridge.Namespace` tables**:

```text
                      ┌─────────────────────────────────────────┐
                      │         rbt-os Capability Core          │
                      │  UserProcess.Domain  │  VfsScope  │ CapRpc│
                      └──────────┬─────────┴─────┬──────┴───┬───┘
                                 │               │          │
                      ┌──────────▼───────────────▼──────────▼───┐
                      │      NtCapBridge (per-domain exec)      │
                      │  • Private Namespace (no ambient \BNO)  │
                      │  • JobObject  ↔ UserProcess.Domain        │
                      │  • \Device\RbtCap\* ↔ CapRpc handlers   │
                      │  • \??\Powerbox\* ↔ single-file grants  │
                      └──────────┬──────────────────┬───────────┘
                                 │                  │
        ┌────────────────────────▼───┐    ┌─────────▼──────────────────────┐
        │ Subsystem 2: Win32 (GUI)   │    │ Subsystem 1: Native Headless/  │
        │ IMAGE_SUBSYSTEM_WINDOWS_GUI│    │ Console Capability Subsystem   │
        │ • user32/gdi32/comctl32    │    │ IMAGE_SUBSYSTEM_NATIVE         │
        │ • Powerbox comdlg32 shim   │    │ • Minimal ntdll (33+ syscalls) │
        │ • Surface via RawSurface   │    │ • Zero win32k / CSRSS overhead │
        │ • Shared Job/Domain budget │    │ • CLI/worker/build/archive svc │
        └────────────────────────────┘    │ • Talks \Device\RbtCap\* + IPC │
                                          └────────────────────────────────┘
```

### Shared Executive Contracts Across Subsystems

1. **Single Launcher, Explicit Dispatch:** The PE loader inspects `OptionalHeader.Subsystem`:
   - `IMAGE_SUBSYSTEM_WINDOWS_GUI` (`2`) / `WINDOWS_CUI` (`3`): attaches the Win32 personality DLL closure (`ntdll`, `kernel32`, `user32`/`gdi32`), Powerbox `comdlg32` shim, and a `RawSurface` display grant.
   - `IMAGE_SUBSYSTEM_NATIVE` (`1`): launches directly into ring 3 with only `ntdll`, a private `NtCapBridge.Namespace`, explicit `\Device\RbtCap\*` mounts, and optional Powerbox/stdin/stdout pipe grants — zero `win32k.sys`, zero `csrss.exe`, zero registry hive.
2. **Shared Job & Domain Accounting:** Both subsystems' sessions are assigned to the **same `NtCapBridge.JobObject` hierarchy**. A Win32 IDE (`7zFM` / `Notepad++`) spawning a headless `IMAGE_SUBSYSTEM_NATIVE` worker (e.g., archive compressor, indexer, compiler) creates a nested child job (`createNestedJob`) whose memory, session, and thread caps are strictly carved from the parent app's `UserProcess.Domain`. Closing the GUI app calls `terminateJob` and deterministically reaps every worker and revokes every grant in one atomic step.
3. **Explicit Cross-Subsystem Communication:** Instead of global ALPC ports or `\BaseNamedObjects\Global\...`, the launcher mints a `SharedEventGrant` (plus optional `CapRpc` channel mapped as `\Device\RbtCap\<peer>`) and mounts attenuated handles into both the Win32 and Native sessions. Neither subsystem can discover or connect to unrelated sessions.
4. **Revocation Without Process Corruption:** Every cross-subsystem reference (`SharedEventGrant`, `DeviceGrant`, `FileGrant`) is generation-tagged. Revoking a grant cleanly returns `STATUS_ACCESS_DENIED` on the next syscall rather than tearing down shared global tables.

---

## 4. Verification & Reproducibility

- **Unit & Integration Tests:** [`scripts/test_nt_caps.fsx`](../scripts/test_nt_caps.fsx) (`dotnet fsi --define:HOST_TEST`) verifies all 4 invariants (namespace isolation + explicit attenuated sharing + revocation, nested Job Objects + `UserProcess.Domain` cascade teardown + 100% budget conservation, `\Device\RbtCap\*` deny-by-default + IOCTL allowlists + `Fonts/1`/`Packages/1`/`Clipboard/1` dispatch, and Powerbox single-file injection + sibling/`C:\`/UNC/ADS rejection + `FileGrant` & parent `VfsScope.Grant` revocation) plus `NtCapBridge.bootProbe ()`.
- **Legacy NT Regression Check:** `dotnet fsi user/nt/test.fsx` runs unmodified with zero regressions.
- **Architecture Check:** `python3 scripts/check_architecture.py --report /home/dave/Dev/rbt-os os/nt_cap_bridge.fs` reports `0 candidates`.

---

## 5. Evolution to Pure-F# Canonical `rbt_nt.dll` (Waves 1–3)

The capability invariants established in this document — private per-domain namespaces, `UserProcess.Domain`-backed budgets, fail-closed virtual capability devices, and Powerbox single-file `VfsScope` injection — have since evolved beyond a ring-3 ReactOS executive bridge into a **100% pure-F# canonical shared-`.text` NT environment**:

- **[pure-fsharp-nt-architecture.md](pure-fsharp-nt-architecture.md)** documents the single SHA-256-pinned `rbt_nt.dll` + 26 code-free PE export-forwarder facades covering Wave 1 (crypto/net/TLS 1.3/WIC/Powerbox/Shell/DWrite/D2D1/DWM/WASAPI/XInput/Win10Core/CoWReg/WinInet/D3D9/DXVA2), Wave 2 (zero-`win32k` `gdi32`/`msimg32`/`user32`), and Wave 3 (`ntdll`/`kernel32`/`kernelbase` pure-F# core: `NtHandleTable`, `NtVad`, `NtSync`, `NtSehPe`, `NtFileDirect`, `EnvBuf`), verified with **859/859** consumer checks + **9/9** capability-denial checks on canonical `rbt_nt.dll` and **76/76 FSI + 33/33 Wine 9** checks on Wave 3.
- **[smp-and-shared-heap-environments.md](smp-and-shared-heap-environments.md)** documents the underlying RBT-OS SMP ring-3 syscall ABI (`0x63`–`0x66`, `SWAPGS`, `RbtUserExceptionFrame`, one-shot `PAGE_GUARD`) and generic `SharedRuntime.fs` multi-thread heap gate powering both `rbt_nt.dll` and `librbt_c.so.1`.
