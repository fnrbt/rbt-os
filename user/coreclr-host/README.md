# Ring-3 CoreCLR Host (`user/coreclr-host`)

Minimal strict-W^X CoreCLR host for `rbt-os` user processes (`UserProcess`).

## Files

- `coreclr_host.c` — Loads `libcoreclr.so` via capability-backed `dlopen`
  (`/pkg` first, then `/usr/lib`), resolves `coreclr_initialize`,
  `coreclr_execute_assembly`, and `coreclr_shutdown`, builds
  `TRUSTED_PLATFORM_ASSEMBLIES` strictly from `/pkg` and `/usr/lib` (zero
  ambient host Linux paths), and enables:
  - `DOTNET_EnableWriteXorExecute=1`
  - `DOTNET_EnableDiagnostics=0`
  - `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`
- `pack_rpk1.py` — Packs native `.so` libraries and managed `.dll` assemblies
  into the `RPK1` bundle format parsed by `user/libc/PalHost.fs`
  (`provisionRuntimePackage`) and mounted at `/pkg` by `rbt_musl_crt0.c`.
- `build.sh` — Reproducible build script for `coreclr-host.elf` and optional
  `--pack-rpk1 <out.rpk1>`.

## Shared-Object Arena Geometry (`rbt_musl_dl.h` / `PalHost.fs`)

Keep these constants in lockstep between `user/libc/rbt_musl_dl.h` and
`PalHost.fs`:

| Constant | Value |
| --- | --- |
| `RBT_SO_ARENA_BASE` / `soArenaBase` | `0x0000008015000000` |
| `RBT_SO_SLOT_COUNT` / `soSlotCount` | `8` |
| `RBT_SO_SLOT_STRIDE` / `soSlotStride` | `0x01000000` (16 MiB) |
| `RBT_SO_SLOT_RX_BYTES` / `soSlotRxBytes` | `0x00F00000` (15 MiB RO+RX, 3840 pages) |
| `RBT_SO_SLOT_RW_PAGES` / `soSlotRwPages` | `256` (1 MiB RW) |

## Audited Symbol Coverage vs `librbt_musl.a` (2140 defined global symbols)

- `libSystem.Native.so` — **0** missing strong symbols (4 weak)
- `libSkiaSharp.so` (`2.88.9`) — **0** missing strong symbols (2 weak)
- `libHarfBuzzSharp.so` (`8.3.1.1`) — **0** missing strong symbols (2 weak)
- `libclrjit.so` (`10.0.16`) — **22** missing strong C++ ABI / EH symbols (4 weak)
- `libcoreclr.so` (`10.0.16`) — **28** missing strong C++ ABI / EH symbols (10 weak)

Exact union of the **28** missing strong symbols (all 28 are present in the
host's GCC 15 `/usr/lib/gcc/x86_64-linux-gnu/15/libstdc++.a` and `libgcc_eh.a`):

- Unwind / personality: `_Unwind_Resume`, `__gxx_personality_v0`
- Allocation: `_Znwm`, `_ZnwmRKSt9nothrow_t`, `_Znam`, `_ZnamRKSt9nothrow_t`,
  `_ZdlPv`, `_ZdlPvRKSt9nothrow_t`, `_ZdaPv`, `_ZSt7nothrow`
- Throw / terminate: `_ZSt20__throw_length_errorPKc`,
  `_ZSt28__throw_bad_array_new_lengthv`, `_ZSt9terminatev`
- RTTI vtables: `_ZTVN10__cxxabiv117__class_type_infoE`,
  `_ZTVN10__cxxabiv119__pointer_type_infoE`,
  `_ZTVN10__cxxabiv120__si_class_type_infoE`
- `__cxa_*` runtime: `__cxa_allocate_exception`, `__cxa_begin_catch`,
  `__cxa_call_unexpected`, `__cxa_end_catch`, `__cxa_free_exception`,
  `__cxa_guard_abort`, `__cxa_guard_acquire`, `__cxa_guard_release`,
  `__cxa_pure_virtual`, `__cxa_rethrow`, `__cxa_thread_atexit`, `__cxa_throw`

Host `libstdc++.a` is compiled against glibc, so `build.sh` leaves
`LINK_CXX_ABI=0` by default to avoid mixing glibc objects into a musl guest;
pass `LINK_CXX_ABI=1 LIBSTDCPP_A=... LIBGCC_EH_A=...` with musl-targeted
archives when linking a full CoreCLR host image.
