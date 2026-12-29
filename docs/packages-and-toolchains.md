# Packages/1 & Language Toolchains Empirical Lab Report

This report documents the empirical evaluation of language package managers and runtimes against `rbt-os`'s capability-isolated, immutable, content-addressed `Packages/1` store (`user/packages/packages.fs`) and ring-3 PAL ABI (`user/dotnet-pal/rbt_pal.h`, `os/pal_probe.fs`).

All local numbers below were measured directly by running:

- `dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST scripts/test_packages.fsx` — **177 passed, 0 failed**
- `dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST scripts/test_pkg_loader.fsx` — **33 passed, 0 failed** (`PkgLoaderProbe.bootProbe ()`: **15 passed, 0 failed**)
- `rbtc --kernel --define ADDR64 --define RBT` on `harness/probes/pkg_loader_probe.fs` — **compiled cleanly**, `text=628316 rodata=9960 data=1032 symbols=317 relocs=519 datarelocs=53`, **0 undefined symbols**
- `python3 scripts/test_pkg_toolchains.py` — **RESULT: PASS**
- `python3 scripts/check_architecture.py --report . harness/probes/pkg_loader_probe.fs` — **0 candidates**

---

## 1. Local Toolchain Inventory (Host Probe)

| Toolchain | Status on Host | Measured Version / Notes |
| --- | --- | --- |
| `dotnet` | **FOUND** | SDK `10.0.116`, Runtime `Microsoft.NETCore.App 10.0.16`, NativeAOT ILCompiler `10.0.15` & `10.0.16` cached in `~/.nuget/packages/` |
| `python3` | **FOUND** | `Python 3.14.4` (`49` native `.so` modules in `lib-dynload`, `627` `.py` stdlib files) |
| `node` / `npm` | **FOUND** | Node `v24.22.2` / npm `11.19.1` |
| `gcc` / `ld` / `nm` / `readelf` | **FOUND** | GCC `15.2.0` (used to build `user/dotnet-pal/test_pal_guest.elf`) |
| `uv`, `pip`, `pip3` | MISSING | Not installed locally; pure-wheel format tested directly via `zipimport` + `PkgLoaderProbe` |
| `go` | MISSING | Not installed locally (cannot claim empirical `GOMODCACHE` run) |
| `rustc`, `cargo` | MISSING | Not installed locally |
| `erl`, `erlc` | MISSING | Not installed locally (OTP IFF `FOR1`/`BEAM` loader tested via `PkgLoaderProbe`) |
| `java`, `javac` | MISSING | Not installed locally (JVM `.jar` + `0xCAFEBABE` loader tested via `PkgLoaderProbe`) |
| `clang`, `wasm-ld` | MISSING | Not installed locally |

---

## 2. Empirical Results by Ecosystem

### 2.1 `rbt-os` Native (`.rbo` + `Packages/1` + `ManagedLink`)
- **Fit**: **Native ring-0 / Home fit** (when carrying `TrustedManagedRbo` provenance).
- `user/packages/packages.fs` enforces pure-F# FIPS 180-4 SHA-256 content addressing over canonically sorted assets, double-buffered CRC-32 index commits, strict relative path validation, and provenance separation.
- `harness/probes/pkg_loader_probe.fs` proves end-to-end:
  - Order-independent canonical SHA-256 digest and conflicting-provenance rejection (`Err Denied`).
  - Denial (a): `requireTrustedRbo` rejects `UntrustedArtifact` (`Err UntrustedForNative`).
  - Denial (b): `../`, leading `/`, `\\`, `./` rejected (`Err InvalidAsset`).
  - Denial (c): `Packages.resolve` rejects packages outside the caller's `ClosureGrant` (`Err Denied`).
  - Denial (d): mutation blocked via `asReadOnlyVfs` (`VfsScope.Err VfsScope.Denied`), caller input buffer mutation isolation, and single-bit flip on backing storage rejected by SHA-256 (`Err CorruptStore`).
  - Denial (e): atomic profile closure switch (`v1 -> v2`), rollback (`v2 -> v1`), and immediate `revokeProfileGrants` invalidation (`Err Revoked`).

### 2.2 .NET (`dotnet` 10.0.116 / Runtime 10.0.16)
- **Empirical runtime composition** (`/usr/lib/dotnet/shared/Microsoft.NETCore.App/10.0.16`):
  - **172 managed CLR `.dll`s** (all verified with non-zero PE data directory #14 / `COMDescriptor` header)
  - **0 non-CLR `.dll`s**
  - **13 native `.so` libraries**: `libSystem.Globalization.Native.so`, `libSystem.IO.Compression.Native.so`, `libSystem.Native.so`, `libSystem.Net.Security.Native.so`, `libSystem.Security.Cryptography.Native.OpenSsl.so`, `libclrgc.so`, `libclrgcexp.so`, `libclrjit.so`, `libcoreclr.so`, `libcoreclrtraceptprovider.so`, `libhostpolicy.so`, `libmscordaccore.so`, `libmscordbi.so`.
- **Empirical offline / read-only cache findings**:
  - `dotnet fsi` (**CLI/SDK host**) **FAILS** under a strictly read-only `HOME`/`DOTNET_CLI_HOME`: first with `UnauthorizedAccessException` trying to `mkdir DOTNET_CLI_HOME/.dotnet`, and even with a writable `DOTNET_CLI_HOME`, with `IOException: 'NuGet-Migrations'` creating a named OS mutex.
  - `dotnet exec <app.dll>` (**runtime muxer only**, compiled offline via `fsc.dll --noframework --targetprofile:netcore`) **PASSES** with **zero writes (`dotnet_exec_ro_home_writes=0`)** to read-only `HOME`, `DOTNET_CLI_HOME`, `NUGET_PACKAGES`, and `DOTNET_BUNDLE_EXTRACT_BASE_DIR`:
    - `globalization_invariant=true` (`DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`)
    - `tpa_count=175`, `tpa_has_corelib=true`, `tpa_any_missing=false`
    - `alc_stream_load=System.Console` via collectible `AssemblyLoadContext.LoadFromStream`
- **Loader adapter (`harness/probes/pkg_loader_probe.fs`)**: `loadDotNetTpaClosure` reads an explicit `tpa.list` inside the granted `Packages/1` `PackageView`, wraps each PE/CLR DLL in an immutable `FrozenBuf` / `FrozenAsset`, rejects pure native PE DLLs (missing CLR directory #14) and `.so`/`.dylib` entries, rejects traversal, and denies unlisted assemblies.
- **Fit**: **Two-tier**. Pure managed IL closures fit `Packages/1` cleanly inside a ring-3 runtime user process (once the runtime itself exists); `dotnet` CLI / NuGet restore (with MSBuild targets and analyzers that execute arbitrary code at build time) belong in a **builder user process or Linux VM**.

### 2.3 Python (`Python 3.14.4`)
- **Empirical stdlib audit**: `49` native `.so` modules in `lib-dynload` alongside `627` pure `.py` modules.
- **Empirical offline / read-only wheel probe** (`python3 -I -S`, `PYTHONDONTWRITEBYTECODE=1`, `PYTHONNOUSERSITE=1`, `PYTHONSAFEPATH=1`, `chmod 0444` wheel, `chmod 0555` `HOME` and package dir):
  - `pure_wheel_zipimport=PASS (PEP 451 __loader__.get_source)`
  - `ro_home_writes=0`
  - Simulated C-extension wheel (`_fast.cpython-314-x86_64-linux-gnu.so`) fails `zipimport` (`cext_zipimport=FAIL_AS_EXPECTED`) because POSIX `dlopen` cannot load a `.so` straight out of a read-only ZIP without extracting it to writable storage.
- **Loader adapter (`harness/probes/pkg_loader_probe.fs`)**: `openPyPureWheel` parses ZIP central directory entries directly from `Packages/1` bytes, requires `*.dist-info/WHEEL` containing `Root-Is-Purelib: true`, rejects `.so`/`.pyd`/`.dylib` members and `../`/leading-`/` member names, and imports dotted modules (`demo_pkg.hello`) from frozen bytes.
- **Fit**:
  - **Pure-Python wheels (`py3-none-any`)**: **Good fit** for a ring-3 CPython/bytecode user process over `Packages/1` read-only `FrozenBuf`s (with `__pycache__` disabled or redirected to ephemeral RAM).
  - **C-extension wheels / sdists (`setup.py`, `setuptools`, `scikit-build`, `maturin`)**: **Do NOT fit** native capability user processes — run inside a **builder user process or dedicated Docker Linux VM** because they install/execute arbitrary native `.so` code and often run native build scripts at install time.

### 2.4 Node.js (`v24.22.2`) / npm (`11.19.1`)
- **Empirical findings**:
  - `--experimental-policy` was **removed** in Node 24 (`supports_experimental_policy=False`).
  - `--permission --allow-fs-read=<ro_dir>` **PASSES** read-only `NODE_PATH` loading (`value=42`, `ro_home_writes=0`).
  - `npm` supports `--ignore-scripts` (`True`) to suppress `postinstall` / `node-gyp` native builds.
- **Fit**: Pure JS bundles can run inside a ring-3 JS user process with `--permission`-style capability gating; `npm install` (especially packages using `node-gyp`, native `.node` addons, or `postinstall` scripts) belongs strictly in a **builder user process or Linux VM**.

### 2.5 Erlang (`.beam`), JVM (`.jar`), Go, Rust (Format / Design Assessment)
*(Not installed on this host — no local CLI benchmarks claimed.)*

| Ecosystem | Runtime Artifact Model | `Packages/1` Fit | Why |
| --- | --- | --- | --- |
| **Erlang / OTP (`.beam`)** | Self-contained IFF `FOR1`/`BEAM` chunk files loaded by code server | **Strong fit** (pure `.beam`) | `loadBeamModule` in `harness/probes/pkg_loader_probe.fs` parses `FOR1`/`BEAM` + `AtU8` + `Code` and rejects mismatched module atoms. NIFs (`.so` native code) must be rejected or isolated in a Linux VM. |
| **JVM (`.jar`)** | ZIP archive with `META-INF/MANIFEST.MF` + `0xCAFEBABE` `.class` bytecode | **Strong fit** (pure bytecode) | `openJvmJar` parses ZIP central directory, requires `MANIFEST.MF`, rejects JNI `.so`/`.dll`/`.dylib`/`.jnilib`, and checks `0xCAFEBABE` + major version bounds. Build plugins (Gradle/Maven) belong in a builder user process. |
| **Go** | Statically linked native binaries; module downloads are immutable source trees (`GOMODCACHE`) | **Builder / Linux VM** | Source modules compile to native code at build time; `cgo` pulls C toolchains and shared libs. Good candidate for reproducible *offline* builds in a builder VM emitting vetted ring-3 ELFs. |
| **Rust (`cargo`)** | Source crates compiled with arbitrary `build.rs` scripts and proc-macro dylibs | **Builder / Linux VM** | `build.rs` and proc-macros execute arbitrary host native code *during compilation*. Never run `cargo build` with ambient host authority; compile in a builder VM and ship resulting static ring-3 ELF or `wasm32` artifact. |

---

## 3. `user/dotnet-pal` & `user/libc` Empirical Audit

### 3.1 `user/dotnet-pal` ELF Audit vs `os/pal_probe.fs`
- `rbt_pal.h` defines **13** `RBT_SYS_*` syscalls (`0x1001`..`0x100D`); `os/pal_probe.fs` matches all **13/13** byte-for-byte (`mismatches=[]`).
- `user/dotnet-pal/build_gcc.sh` produces an **8,728-byte** freestanding binary:
  - `ET_EXEC=True`, `x86_64=True`
  - `PT_INTERP=False`, `PT_DYNAMIC=False`
  - `rwx_segments=0` (strict W^X)
  - `undefined_symbols=0`

### 3.2 `user/libc` Static Audit (`user/libc/runtime.c` & `build.sh`)
- `uses_rbt_pal_h=False` — `user/libc` does **not** yet target the capability PAL ABI.
- `abort_uses_linux_sys_exit_60=True` — `abort()` still emits raw Linux `syscall 60` instead of `RBT_SYS_EXIT` (`0x100D`).
- `static_heap_arena=192u << 20` — fixed 192 MiB BSS arena, single-threaded allocator (`malloc`/`free`/`calloc`/`realloc`/`aligned_alloc`/`posix_memalign`) with `__errno_location` returning a single static `int`.
- `includes_linux_dir=False`, `network=False`, `signal=False`, `pthread=False` — clean minimal musl subset (great for media/decoder workers, insufficient as-is for multi-threaded .NET NativeAOT).

### 3.3 Exact .NET 10 NativeAOT OS Symbol Gap (`libRuntime.WorkstationGC.a`)
From `nm -u` on `/home/dave/.nuget/packages/microsoft.netcore.app.runtime.nativeaot.linux-x64/10.0.16/runtimes/linux-x64/native/libRuntime.WorkstationGC.a` (`854` total undefined symbols, **26** key OS/libc imports):

| Category | Undefined Symbols in `libRuntime.WorkstationGC.a` | Mapping to `rbt_pal.h` / `rbt-os` |
| --- | --- | --- |
| Memory | `mmap64`, `munmap`, `mprotect` | Direct match: `RBT_SYS_ALLOC_PAGES`, `RBT_SYS_FREE_PAGES`, `RBT_SYS_PROTECT_PAGES` |
| Threading & TLS | `pthread_create`, `pthread_self`, `pthread_mutex_*`, `pthread_cond_*`, `pthread_rwlock_*`, `pthread_key_create`, `pthread_setspecific`, `sched_yield` | Implement thin POSIX-subset shim over `RBT_SYS_SPAWN_THREAD`, `RBT_SYS_EXIT_THREAD`, `RBT_SYS_FUTEX_WAIT`, `RBT_SYS_FUTEX_WAKE`, `RBT_SYS_SET_FS_BASE` |
| Faults / Signals | `sigaction`, `pthread_sigmask`, `pthread_kill` | Map `#PF` guard/write-barrier faults to `RBT_SYS_REGISTER_FAULT_UPCALL`; stub or cooperate for GC thread suspension |
| Clock / Entropy | `clock_gettime` (plus `getrandom` in `libSystem.Native.a`) | Direct match: `RBT_SYS_CLOCK_NOW_NS`, `RBT_SYS_GET_RANDOM` |
| Heap / Errno | `malloc`, `free`, `calloc`, `realloc`, `__errno_location`, `abort`, `getenv` | Already in `user/libc/runtime.c` — must switch `__errno_location` to `%fs:8` TLS and `abort()` to `RBT_SYS_EXIT` |
| Ambient FS / Dynamic Load | `opendir`, `readdir64`, `closedir`, `open`, `read`, `write`, `close`, `dlopen`, `dlsym`, `syscall` | **Do NOT emulate Linux FS/dlopen**: return `-ENOSYS`/`-EACCES` and route immutable assets through `RBT_SYS_PKG_OPEN_ASSET` |

*(The NativeAOT package also provides 19 static `.a` archives including `libRuntime.WorkstationGC.a` (8.0M), `libRuntime.ServerGC.a` (11M), `libaotminipal.a` (150K), `libSystem.Native.a` (610K), `libSystem.Globalization.Native.a` (486K), and `libSystem.IO.Compression.Native.a` (30K).)*

---

## 4. Concrete Next Steps for `.NET` NativeAOT + `user/libc`

1. **Decouple `user/libc/runtime.c` from Linux syscall 60**: behind a `-DRBT_PAL` build flag, route `abort()` to `rbt_pal_exit(134)`, switch `__errno_location()` to `rbt_pal_errno()` (`%fs:8`), and replace the fixed `192 MiB` static BSS arena with `rbt_pal_alloc_pages` / `rbt_pal_free_pages` chunks so guests don't reserve 192 MiB upfront.
2. **Build a thin `user/dotnet-pal/rbt_aot_pal.c` adapter**: implement the minimal subset of `mmap64`/`munmap`/`mprotect`, `pthread_*` (backed by `rbt_pal_spawn_thread` + futexes + `%fs` TLS), `clock_gettime`, `getrandom`, and `sigaction` (mapping `SIGSEGV` guard/write-barrier faults onto `rbt_pal_register_fault_upcall`).
3. **Link a tiny NativeAOT smoke guest** with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` (eliminating ICU), `libRuntime.WorkstationGC.a`, `libaotminipal.a`, `libSystem.Native.a` (stubbing `opendir`/`dlopen` to fail closed), and run it under `PalProbe` on KVM!
4. **Keep untrusted build/install pipelines outside ring-0**: run `pip`/`uv` C-extension builds, `npm install` (`node-gyp`), `cargo build` (`build.rs`), and NuGet MSBuild restores inside a dedicated builder user process or Linux VM that emits immutable, SHA-256-hashed artifacts into `Packages/1`.
5. **Preserve strict provenance separation**: only `rbt-compiler`-attested `TrustedManagedRbo` bundles may ever reach `Packages.requireTrustedRbo` -> `ManagedLink`; every third-party bytecode, wheel, JAR, BEAM, or NativeAOT ELF stays `UntrustedArtifact` inside `UserProcess`.

---

## 5. Wave 3 Integration Snippet (Not Applied Here)

`os/files.txt` (insert right after `user/packages/packages.fs`):

```text
user/packages/packages.fs
harness/probes/pkg_loader_probe.fs
```

`os/kernel.fs`:

```fsharp
// Near boot flags (around line 173):
let private pkgLoaderProbe = fwcfgFind "opt/fsc/pkg-loader-probe" <> 0

// Near boot probes (around line 1138):
if pkgLoaderProbe then PkgLoaderProbe.bootProbe ()
```
