# Pure-F# Canonical NT Architecture (`rbt_nt.dll`)

Architecture and status of RBT-OS's pure-F# Win64 NT environment — replacing the ring-3 ReactOS kernel/executive and `win32k.sys` with **one canonical shared-`.text` `rbt_nt.dll`** plus **26 code-free PE export-forwarder facades**, where runtime capability handles enforce 100% of authority fail-closed.

> **Related docs:** [nt-capability-symbiosis.md](nt-capability-symbiosis.md) (capability model & original ReactOS gap audit) · [smp-and-shared-heap-environments.md](smp-and-shared-heap-environments.md) (syscalls `0x63`–`0x66`, `SharedRuntime.fs`, `EnvBuf`) · [Pushing the Capability Model Deep into the OS](trusted-code-and-loading.md#6-pushing-the-capability-model-deep-into-the-os-itself).

---

## 1. Core Principle: Static Code Is Never Authority

An earlier split-DLL design risked treating "which DLL binary an app can map" as the security boundary, duplicating `.text` pages across per-app bundles. RBT-OS enforces the stricter capability invariant:

- **One canonical immutable `rbt_nt.dll` (~3.3 MiB, pinned by SHA-256):** houses all pure-F# NT environment subsystems in read-only `.text`/`.rdata` pages shared across every NT process on the system.
- **26 code-free read-only PE export-forwarder facades:** each Win64 DLL name (`bcrypt.dll`, `ws2_32.dll`, `gdi32.dll`, `user32.dll`, `dwrite.dll`, `d2d1.dll`, `kernel32.dll`, API-set forwarders, etc.) is a tiny PE containing **zero executable code** — only an export directory forwarding every Win64 symbol to `rbt_nt.<Export>`.
- **100% runtime capability enforcement:** mapping `rbt_nt.dll` (and any facade) confers **zero** network, filesystem, audio capture, display capture, TLS root, registry write, global hook, or clipboard authority. Every privileged operation checks an explicit per-process capability grant inside `rbt_nt.dll` and fails closed when absent.
- **Single-heap unified data plane + `EnvBuf` cleaners:** subsystems inside `rbt_nt.dll` (e.g., `dwrite` + `d2d1`, `gdi32` + `user32`, `dxva2` + `d3d9`, `NtFileDirect` + `NtSync` IOCP) share the process's single private moving GC heap for small state while bulk pixel surfaces, font tables, I/O buffers, and section views live in off-heap ref-counted `EnvBuf` buffers reclaimed deterministically by GC cleaners.

### The 26 Canonical Code-Free PE Facades (`projection.py`)

| Category | Code-Free Facade DLLs (Forwarding to `rbt_nt.dll`) |
| --- | --- |
| **Crypto, TLS & Networking** | `bcrypt.dll`, `ws2_32.dll`, `wininet.dll`, `secur32.dll` |
| **Imaging, Shell & Powerbox** | `windowscodecs.dll`, `comdlg32.dll`, `rbt_shell32.dll` |
| **2D/Text/Composition/Media** | `dwrite.dll`, `d2d1.dll`, `dwmapi.dll`, `dxva2.dll` |
| **Audio & Input** | `mmdevapi.dll`, `avrt.dll`, `xinput1_4.dll` |
| **Zero-`win32k` GDI & User32** | `gdi32.dll`, `msimg32.dll`, `user32.dll` |
| **Win10 Core, Registry & API Sets** | `kernel32.dll`, `advapi32.dll`, `api-ms-win-core-file-l1-2-0.dll`, `api-ms-win-core-handle-l1-1-0.dll`, `api-ms-win-core-heap-l1-2-0.dll`, `api-ms-win-core-processthreads-l1-1-2.dll`, `api-ms-win-core-registry-l1-1-0.dll`, `api-ms-win-core-synch-l1-2-0.dll`, `api-ms-win-core-sysinfo-l1-2-1.dll` |

*(Legacy desktop fragments such as `d3d9.dll`, `d3dx9_34.dll`, `d3dx9_43.dll`, `crypt32.dll`, `winhttp.dll`, `dsound.dll`, `winmm.dll`, `xaudio2_7.dll`, `xinput1_3.dll`, `dinput8.dll`, `avifil32.dll`, `msacm32.dll`, `winspool.drv` remain checked in `projection.py` as well.)*

---

## 2. Three-Wave Pure-F# Architecture

### Wave 1 — User-Space Win32 / DirectX / Security / Media Subsystems
All built in pure F# on top of RBT-OS sibling libraries and compiled directly into canonical `rbt_nt.dll`:

- **Crypto & TLS 1.3 (`bcrypt.dll`, `secur32.dll`):** pure-F# `Bcrypt.fs` (kernel entropy hook) and `Schannel.fs` backed by `rbt-tls` (TLS 1.2/1.3, DER/X.509) and `NtTrust` explicit trust-anchor grants (untrusted roots fail closed with `SEC_E_UNTRUSTED_ROOT`).
- **Networking (`ws2_32.dll`, `wininet.dll`):** capability-gated Winsock2 and WinInet (`Ws2_32.fs`, `WinInet.fs`) over explicit transport grants (zero ambient sockets).
- **WIC, Powerbox & Shell (`windowscodecs.dll`, `comdlg32.dll`, `rbt_shell32.dll`):** PNG/JPEG/BMP/GIF/ICO decoding via `rbt-image` (`Wic.fs`); Powerbox file open/save dialogs and scoped profile shell activation (`PowerboxShell.fs`) with zero ambient filesystem enumeration.
- **DirectWrite, Direct2D & DWM (`dwrite.dll`, `d2d1.dll`, `dwmapi.dll`):** OpenType parsing via `rbt-text` (`DWrite.fs`), 2D rasterization via `rbt-renderer` (`D2D1.fs`) sharing `EnvBuf` targets in the unified heap, and DWM flush/capability-gated thumbnail denial (`DwmApi.fs`).
- **Audio & Gamepad (`mmdevapi.dll`, `avrt.dll`, `xinput1_4.dll`):** WASAPI render/capture capability gating (`Wasapi.fs`), MMCSS thread class shims, and XInput 1.4.
- **Win10 Core & CoW Registry (`kernel32.dll`, `advapi32.dll`, 7 `api-ms-win-core-*` API sets):** `Win10Core.fs` and per-app copy-on-write registry (`CowRegistry.fs`) blocking ambient writes to persistence keys (`Run`).
- **D3D9, D3D11/DXGI & Zero-Copy DXVA2 (`d3d9.dll`, `dxgi.dll`, `d3d11.dll`, `dxva2.dll`):** F# D3D9 frontend (`user/win/d3d9/`), pure-F# **`dxgi.dll` + `d3d11.dll` + `DxbcReader.fs` -> `rbt-gpu` Common IR (`Gpu.Ir.Kernel`)** with **zero LLVM** and off-heap `EnvBuf` resources (`nt-eat-reactos/d3d11-dxgi`), and `Dxva2.fs` bound directly to `Video/1` `GpuImage` leases (see [video-codec-virtiofs-and-waydroid.md](video-codec-virtiofs-and-waydroid.md)).
- **Win10+ Advanced Runtime (`NtProcPipeJob.fs`, `Win10NetCrypto.fs`, `Win10ThreadPool.fs`):** capability-scoped `CreateProcessW` + attribute lists + monotonic `CreateRestrictedToken`, Named Pipes (Mojo IPC over off-heap `EnvBuf` `RingLink` + overlapped IOCP), `JobObject` -> `Launch.Root`/`UserProcess.Domain` budgets, `crypt32` (`NtTrust` + `Fsssl.X509` + per-domain AES-256-GCM DPAPI), `dnsapi`, `iphlpapi`, `winhttp` TLS 1.3 (`rbt-tls`), `WaitOnAddress` over `0x64` futex, and Windows Thread Pool (`nt-eat-reactos/win10-advanced`).
- **WinGet App Store (`WinGetCatalog.fs` + `AppStoreApp.fs`, zero `AppXSVC`):** pure-F# `winget-pkgs` catalog backend, SHA-256 verifier, and zero-AppX importer compiling freestanding under `rbtc --kernel` (`winget-appstore`). Eliminates `AppXSVC`, global `C:\Program Files`, and global `HKLM`: every imported Windows app lands in an isolated `RPK1` CoW generation + scoped `Vfs/1` root + isolated `CowRegistry` delta over canonical `rbt_nt.dll`.

### Wave 2 — Zero-`win32k` `gdi32` / `msimg32` / `user32`
Eliminates `win32k.sys` completely by running GDI and Win32 windowing in-process in pure F# (`GdiTypes.fs`, `GdiFont.fs`, `GdiRaster.fs`, `GdiExports.fs`, `UserTypes.fs`, `UserCore.fs`, `UserRes.fs`, `UserExports.fs`):
- Off-heap `EnvBuf` DIB sections and window surfaces presented over RBT-OS surface grants.
- **Capability boundaries enforced inside `gdi32`/`user32`:** `BitBlt(GetDC(0))` desktop screen capture returns `FALSE`; global `SetWindowsHookExW(tid = 0)` returns `NULL`; unconsented ambient `GetClipboardData` returns `NULL` unless a paste broker grant is active.

### Wave 3 — Pure-F# NT Core (`ntdll` / `kernel32` / `kernelbase`)
Staged in `wave3-nt-core` (`rbt_nt_wave3.dll`, 7 pure-F# modules, zero C production code) targeting the RBT-OS SMP ring-3 syscalls (`0x63`–`0x66`) via `NtPal.fs` (with a dual Win64/Wine 9 & FSI host backend):

| Module | Scope & Key Invariants |
| --- | --- |
| **`NtHandleTable.fs`** | Typed discriminated union `NtObject` covering all **11 NT kernel object families** (`FileObj`, `SectionObj`, `EventObj`, `MutexObj`, `SemaphoreObj`, `TimerObj`, `IocpObj`, `ThreadObj`, `ProcessObj`, `RegKeyObj`, `TokenObj`); standard non-zero multiple-of-4 handles + `-1`/`-2` pseudo-handles; `PROTECT_FROM_CLOSE`; `DuplicateHandle`/`CompareObjectHandles`; `EnvBuf` cleaner teardown on `refCount == 0`. |
| **`NtVad.fs`** | Per-region `Free`/`Reserved`/`Committed` VAD tree; strict W^X (`PAGE_EXECUTE_READWRITE` / `PAGE_EXECUTE_WRITECOPY` / `FILE_MAP_WRITE \| FILE_MAP_EXECUTE` always fail closed with `STATUS_ACCESS_DENIED`); `< 4 GiB` `PML4[0]` low-VA mode; one-shot `PAGE_GUARD` fault handling + automatic downward stack growth updating `TEB.StackLimit`; multi-view coherent `SectionObj` backed by ref-counted `EnvBuf`. |
| **`NtSync.fs`** | Off-heap `EnvBuf` TEB at exact Windows x64 offsets (`+0x08` `StackBase`, `+0x10` `StackLimit`, `+0x30` `Self`, `+0x40` `UniqueProcess`, `+0x48` `UniqueThread`, `+0x60` `PEB`, `+0x68` `LastErrorValue`, `+0x1480` `TlsSlots[64]`, `+0x1780` `TlsExpansionSlots[1024]`); TLS/FLS callbacks; futex-backed `SRWLock`, `CRITICAL_SECTION`, `CONDITION_VARIABLE`, `InitOnceExecuteOnce`; Events, Mutexes (recursive + `WAIT_ABANDONED`), Semaphores, WaitableTimers; deadlock-free atomic `WaitForMultipleObjects` (`WaitAll` + `WaitAny`) + alertable APCs; FIFO `IOCP` (`CreateIoCompletionPort`, `GetQueuedCompletionStatus`/`Ex`, `PostQueuedCompletionStatus`). |
| **`NtSehPe.fs`** | Full Win64 `.pdata` (`RUNTIME_FUNCTION`) + `.xdata` (`UNWIND_INFO` v1/v2, all `UNWIND_CODE` opcodes, `EHANDLER`/`UHANDLER`/`CHAININFO`) engine (`RtlLookupFunctionEntry`, `RtlVirtualUnwind`, `RtlDispatchException`, `RtlUnwindEx`, VEH `First=1/0`, `SetUnhandledExceptionFilter`) + strict-W^X Win64 PE32+ dynamic loader (`LdrLoadDll`/`LoadLibraryExW`/`GetProcAddress`/`FreeLibrary`, `DIR64` relocations, forwarded exports, static TLS callbacks, `RT_MANIFEST=24` SxS XML parser). |
| **`NtFileDirect.fs`** | Capability-jailed NT/Win32 file I/O directly over `NtFileWire` / `Vfs/1` (`VfsRightRead`/`Write`/`Create`/`Delete`/`List`): rejects ambient `\??\C:\Windows\...`, `..` traversal, prefix confusion, and writes on read-only grants; overlapped `ReadFile`/`WriteFile` staged via `EnvBuf` posting completions directly into `NtSync` IOCPs. |

---

## 3. Zero-ReactOS-Kernel End State

With Waves 1–3 merged into the canonical `rbt_nt.dll` image, **zero ReactOS kernel or executive code remains** (no ring-3 ReactOS `ntoskrnl`, no `win32k.sys`, no `smss.exe`, no `csrss.exe`, no kernel WDM drivers).

Only **4–5 pure in-process, zero-authority compatibility DLLs** remain outside `rbt_nt.dll` for third-party Win64 apps that import them directly:
- `comctl32.dll` (standard common controls rendering over our pure-F# `user32`/`gdi32`)
- `msvcrt.dll` / `ucrtbase.dll` (C runtime library routines)
- `oleaut32.dll` (in-process `BSTR`/`VARIANT`/`IDispatch` automation helpers)
- In-process `ole32.dll` (local COM marshaling / `IStream` / apartment helpers — zero cross-process ambient DCOM)
- `dbghelp.dll` (optional symbol/minidump inspection over local address space)

None of these DLLs hold or bypass any OS capability: every OS interaction still traverses `rbt_nt.dll` and fails closed without a runtime grant.

---

## 4. WoW64: 32-Bit Windows Apps on Canonical 64-Bit NT

*Status: **Built & verified (staging — `nt-eat-reactos/wow64`, 136/136 PASS)**.*

Running 32-bit x86 Windows (`PE32`) applications on RBT-OS requires **no 32-bit F# compiler backend** and **no second 32-bit copy of the NT implementation** — all NT/Win32 logic stays inside the single canonical 64-bit `rbt_nt.dll` (`Wow64.fs` + `Wow64ThunkGen.fs`):

- **Native hardware Compatibility Mode (`CS = 0x23 <-> CS = 0x33`):** the x86-64 CPU executes 32-bit `PE32` `.exe` and app DLL instructions directly at native speed in hardware Compatibility Mode (`CS = 0x23`) inside the same 64-bit `UserProcess` address space.
- **Reusing existing SMP ring-3 primitives:**
  - 32-bit images, stacks, and heaps allocate cleanly inside the already-built **`< 4 GiB` `PML4[0]` low-VA space** (`VM_FLAG_LOW_VA` on syscall `0x63` / `NtVad`).
  - Per-thread **dual `FS_BASE` + `GS_BASE`** (`SYS_THREAD_CTL` `0x65`) simultaneously binds **`FS_BASE` -> `TEB32`** (for 32-bit app code) and **`GS_BASE` -> `TEB64`** (for canonical 64-bit `rbt_nt.dll` and `SharedRuntime.fs` `%gs:0x30` thread identity).
- **Auto-generated 32-bit PE32 thunk DLLs ("Heaven's Gate"):** each Win32 DLL imported by a 32-bit app is a generated 32-bit PE32 thunk facade that performs a far jump (`jmp 0x33:thunk64`) from Compatibility Mode (`CS = 0x23`) into 64-bit Long Mode (`CS = 0x33`), widens 32-bit pointers, handles, and structs onto the 64-bit ABI, calls directly into canonical 64-bit `rbt_nt.dll`, narrows/copies back output parameters, and returns via `retf` to `CS = 0x23`.
- **Same capability boundary:** because every 32-bit call lands inside the exact same canonical 64-bit `rbt_nt.dll`, WoW64 apps inherit 100% of RBT-OS's runtime capability enforcement (and zero ambient authority) automatically.

---

## 5. Verification Status

### Verified in Staging

1. **Canonical Shared-`.text` `rbt_nt.dll` (Waves 1 + 2):**
   - `audit.py` + `projection.py`: verified all **26** code-free PE facades against one SHA-256-pinned `rbt_nt.dll` (`0` blockers, `0` cycles, `projection.verify = PASS`).
   - **7 real Win64 consumer suites (859/859 checks passed, 0 failed)** running against the exact same `rbt_nt.dll` binary:
     - Wine 9: `test_bcrypt.exe` (301), `test_ws2.exe` (71), `test_wic_c.exe` (136), `test_d2d1_c.exe` (83), `test_wasapi_tls_c.exe` (40) = **631** passed.
     - Native `loader.py`: `test_gdi_abi` + `test_win32_gui` (producing `win32_window_smoke.png`) = **228** passed.
   - **9/9 capability-denial checks passed fail-closed** on the exact same `rbt_nt.dll` SHA-256 (`run_cap_deny.py`, `0` off-heap leaks):
     1. `ws2_32!connect` -> `SOCKET_ERROR` + `WSAEACCES` (`10013`)
     2. `windowscodecs!CreateDecoderFromFilename` -> `E_ACCESSDENIED` (`0x80070005`)
     3. `mmdevapi!GetDefaultAudioEndpoint(eCapture)` -> `E_ACCESSDENIED` (`0x80070005`)
     4. `secur32!InitializeSecurityContextW` (untrusted root) -> `SEC_E_UNTRUSTED_ROOT` (`0x80090325`)
     5. `dwmapi!DwmRegisterThumbnail` -> `E_ACCESSDENIED` (`0x80070005`)
     6. `advapi32!RegCreateKeyExW`/`RegSetValueExW(Run)` -> `ERROR_ACCESS_DENIED` (`5`)
     7. `gdi32!BitBlt(GetDC(0))` screen capture -> `FALSE`
     8. `user32!SetWindowsHookExW(global tid=0)` -> `NULL`
     9. `user32!GetClipboardData` (unconsented ambient sniff) -> `NULL`
2. **Wave 3 Pure-F# NT Core (`rbt_nt_wave3.dll`):**
   - Host FSI suite (`test_wave3_fsi.fsx`): **76/76 passed, 0 failed** (`EnvBuf` leak check: `live=0`, `allocs=233 == frees=233`, `cleanerFires=141`).
   - Live Win64 Wine 9 suite (`test_wave3_wine.exe` + dynamically loaded `test_plugin.dll`): **33/33 passed, 0 failed** — real two-frame mingw `.pdata`/`.xdata` `RtlVirtualUnwind`, live `LoadLibraryExW` with `DIR64` relocs + TLS callback + `DllMain` + strict `PAGE_EXECUTE_READ` `.text`, `< 4 GiB` Low-VA allocation (`0x20000000`), one-shot `PAGE_GUARD` stack expansion, multi-threaded atomic `WaitAll` & IOCP, capability-jailed overlapped file I/O, and `EnvBuf` `0` leaks (`allocs=50 == frees=50`).
3. **WoW64 (`nt-eat-reactos/wow64`):** **136/136 passed, 0 failed** — real hardware Compatibility Mode `CS=0x23 <-> CS=0x33` transitions via auto-generated PE32 Heaven's-Gate thunks onto ONE canonical 64-bit `rbt_nt.dll` (`TEB32`/`PEB32`, `< 4 GiB` low-VA, zero 32-bit F# compiler backend).
4. **Pure-F# `dxgi.dll` + `d3d11.dll` + DXBC (`nt-eat-reactos/d3d11-dxgi`):** **80/80 passed, 0 failed** — zero LLVM; real `DxbcReader.fs` -> `rbt-gpu` Common IR (`Gpu.Ir.Kernel`) + `GpuSwRaster` parity + off-heap `EnvBuf` zero-leak verification.
5. **Win10+ Advanced (`nt-eat-reactos/win10-advanced`):** **101/101 passed, 0 failed** — `CreateProcessW` + restricted tokens, Named Pipes Mojo IPC over `EnvBuf` `RingLink`/IOCP, `JobObject` -> `Launch.Root`/`Domain` budgets, `crypt32`/DPAPI, `dnsapi`, `iphlpapi`, `winhttp` TLS 1.3 (`rbt-tls`), `WaitOnAddress` futex, and Windows Thread Pool.
6. **Zero-ReactOS / Zero-Wine Real Win64 Binaries (`zero-reactos-apps`, `winget-real-apps`):**
   - Unmodified Win64 **`hostname.exe`** (`wmainCRTStartup` -> `GetComputerNameW` -> `WriteConsoleW`) booted cleanly with **0 Wine, 0 ReactOS, 0 `EnvBuf` leaks**.
   - Unmodified Win64 **`PUTTY.EXE`** (PuTTY 0.85 x64, 348/348 pure-F# imports, real `WinMainCRTStartup` + `EndPaint` frame capture) booted cleanly with **0 Wine, 0 ReactOS, 0 `EnvBuf` leaks**.
7. **WinGet App Store (`winget-appstore`):** **252/252 passed, 0 failed** — `WinGetCatalog.fs` + `AppStoreApp.fs` (zero `AppXSVC`), freestanding `rbtc --kernel` clean.
8. **Microsoft Edge 159 Milestone E1 (`msedge-bringup`):** **LIVE PASS** — real Microsoft Edge `159.0.4402.70` (`msedge.exe` + 365 MiB `msedge.dll`) executed live with **14 pure-F# facades active inside `msedge.dll`**, overcoming two Wine 9.0 bugs (`ntdll` missing `RtlGetDeviceFamilyInfoEnum` and `kernel32` `BaseThreadInitThunk` forwarder resolution).

### In Progress / Planned
- **Merging Wave 3, WoW64, D3D11/DXGI, and Win10+ Advanced into the main tree's single canonical `rbt_nt.dll`** and wiring `NtPal.fs` live onto RBT-OS syscalls `0x63`–`0x66` under multi-vCPU QEMU/KVM.
- **Full zero-ReactOS desktop cutover:** retiring the ring-3 ReactOS executive in `harness/nt-host/engine/` once Wave 3 + WoW64 boot end-to-end Win32/Win64 desktop apps directly on native RBT-OS SMP ring-3.
- **Microsoft Edge Milestones E2+:** expanding live pure-F# facade cutover beyond E1 toward full interactive multi-process rendering directly on native RBT-OS.
