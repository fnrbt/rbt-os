# models/gpu/Native: the F# Intel GPU model as a NativeAOT shared library

`libfakegpu_model.so` is the `models/gpu/Core` model (`IntelModel`) compiled
with NativeAOT. It exports the C ABI in `fakegpu_model.h`. QEMU's
`fsc-intel-gpu` device (`models/gpu/qemu`) `dlopen`s it and runs the model
inside the QEMU process. This replaces the out-of-process vfio-user server
(`models/gpu/Vfu`).

## Build

```sh
cd models/gpu/Native
dotnet publish -c Release -r linux-x64
# -> bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so  (~4 MB, + .dbg symbols)
```

Use `-p:FakeGpuCoreProject=/path/FakeGpu.Core.fsproj` to build against
another Core checkout.

## Tests (no QEMU)

```sh
cc -O2 -Wall -o host_test test/host_test.c -ldl
./host_test bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so OUTDIR
python3 test/replay.py bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so \
    ../harness/reference/linux_i915.jsonl --snapshot ../harness/reference/dma
```

`host_test.c` implements `fakegpu_host` with a calloc'd RAM, a clock that
the test advances by hand, and a recorded irq list. It covers the following:

- create with bad argv and with a NULL host
- the IDs, the BARs, and model-owned config (`0x50` = `0xc0`)
- BAR0 registers, the framebuffer, and out-of-range access
- the timer path: pipe A enabled by register writes, then a vblank irq
  unmasked, gives one irq per frame through `fakegpu_on_timer`
- PASS at `fakegpu_stop`, the proof file, `snapshot.json`, and the JSONL trace
  (seq contiguous, `finish` last)
- startup time, RSS and thread count

`replay.py` (ctypes) feeds the reference trace through the ABI. It ends up
in the same state as `models/gpu/Core/Replay`: the same set of non-timing read
mismatches, the same irq count, and the finish checksum `0xab171509`
reproduced. It exits 1 while Core itself still differs from the Python
capture.

## Linux i915 probe in QEMU

```sh
models/gpu/Native/run_linux_probe.sh        # WORKDIR, TRACE_JSONL, DMA_SNAPSHOT_DIR, PROOF, ACCEL, VERDICT
```

This is the same guest, kernel, i915 module arguments and model flags as
`models/gpu/harness/run_linux_probe.sh`, but it runs on
`models/gpu/qemu/prefix/bin/qemu-system-x86_64 -device fsc-intel-gpu`.
`qemu.log` is the serial console. `backend.log` is QEMU's stderr, which holds
the model's `[vfio-fakegpu]` lines. The script ends by running
`linux_verdict.py`.

## ABI notes (fakegpu_model.h, version 1)

- **Handle.** `void *m` is a `GCHandle` to a `NativeHost` (`Host.fs`). That
  object holds the model, the DMA/IRQ adapters, the clock and the JSONL
  writer. `fakegpu_destroy` frees it (and runs stop first if stop has not
  run). Every entry point catches all exceptions, logs them to stderr, and
  returns 0/NULL/nothing. A NULL or stale `m` is reported, not dereferenced.
- **`fakegpu_host`.** It is copied at create. The struct and the RAM region
  arrays only need to live for the duration of the call; `opaque` must stay
  valid. All 5 callbacks are required. Host callbacks are only called from
  inside an ABI entry point, on the caller's thread.
- **argv.** It holds flags only (no program name); `argv[argc]` may be NULL.
  Model flags are parsed by `ModelOptions.parse`. On top of those, the host
  reads `--trace-jsonl`, `--trace-jsonl-hash-over` and `--dma-snapshot-dir`.
  `--proof` and `--trace-access` are honoured. vfio-user-only flags
  (`--socket`, `--timeout`, `--exit-on-pass`, `--max-*`, `--irq-*-count`,
  `--vfu-dma-layout`, `--model`) are accepted and ignored. A bad value makes
  create return NULL and print the reason on stderr.
- **`fakegpu_stolen_range` (optional export).** Returns 1 with
  `--stolen-base` and `--stolen-mb` (as bytes) when `--stolen-mb` > 0, and 0
  otherwise. fsc-intel-gpu resolves it with `dlsym` and reserves the range in
  E820 (see `models/gpu/qemu/README.md`). Hosts must cope with it being absent.
- **`fakegpu_aperture_info` / `fakegpu_aperture_runs` (optional exports).**
  - `fakegpu_aperture_info` reports aperture BAR2, PTEs at BAR0 0x800000
    and the flush register GFX_FLSH_CNTL at BAR0 0x101008. It returns 0 when
    BAR2 is absent or BAR0 does not cover the GGTT.
  - `fakegpu_aperture_runs` reads the GGTT straight from BAR0 (no register
    side effects, no trace lines). It uses the same PTE rule as
    `Aperture.translate`: valid and not LM. It reports maximal runs of
    consecutive aperture pages that map consecutive physical pages.
  - fsc-intel-gpu uses both to serve those pages from guest RAM directly.
- **`fakegpu_revision` (optional export).** Returns `--revision N`; the
  default is 0x0C. On ADL-S that is GT D0 / display C0 in i915's
  `intel_step.c`, which logs "display version 12.00 stepping C0". With
  revision 1, i915 logs stepping A2, a pre-production stepping.
- **`--bar4-io`** sets `FAKEGPU_BAR_IO` on BAR4 in `fakegpu_bar_info`.
  Combine it with `--bar4-size 64` to get the 64-byte I/O BAR of real ADL-S
  (the legacy MMIO index/data window). Accesses go to the model's
  RAM-backed BAR4.
- **BARs.** `fakegpu_bar_info(m, i)`: `i` is the list index, `out->index` is
  the PCI BAR number. `fakegpu_bar_read`/`write` take the PCI BAR number.
  An access past the end of a BAR reads zeros and drops writes.
- **Config.** `fakegpu_config_read` returns 0 (QEMU's copy) for the
  standard header (<0x40) and for the MSI capability window 0x80..0x97. That
  window is excluded even without `--pci-msi-cap`, because fsc-intel-gpu
  always puts MSI there. For any other offset, it returns 1 with the model
  value. Every write is forwarded to the model as <=4-byte pieces inside one
  dword.
- **DMA.** `IDmaMemory` maps onto `dma_read`/`dma_write`, but only inside
  the `ram_region_*` list. Ranges outside it fail without calling the host,
  like unmapped IOVA under vfio-user. A range that spans two regions is
  split. With `ram_region_count == 0`, everything goes to the host. Host
  failures (for example, Bus Master Enable off) return "not mapped" to the
  model. The host logs one line on the first such failure and stays quiet
  after that. `DmaMapChanged(start, size, true)` is called for each region
  at `fakegpu_start`, which also writes the JSONL `dma_map` event and, under
  `--trace-access`, the `dma-map` line.
- **Clock.** `IDeviceClock` is implemented on `clock_now_ns` plus a single
  host timer. Scheduled callbacks go into a priority queue (due, then seq).
  The host timer is re-armed whenever the earliest due time changes, and is
  cancelled with `-1` when the queue is empty. `fakegpu_on_timer` runs
  everything that is due (re-reading the clock between callbacks), then
  re-arms. An early or spurious `on_timer` does no harm. Callbacks run
  outside the clock lock. The model takes its own lock inside them. No
  threads are created and nothing blocks. The model only arms the clock for
  events someone can observe (an unmasked vblank irq, pending flips, a
  running DSB, GT work). With a pipe on and every irq masked, no timer
  fires, and counters are computed from `clock_now_ns` when they are read.
- **IRQ.** The model raises interrupts after it releases its lock. They are
  forwarded synchronously to `irq_raise(vector)`. QEMU decides between MSI
  and INTx. The JSONL `irq` event records `index:1`, which is MSI, because
  the library can't tell which one QEMU used.
- **Stop.** `fakegpu_stop` does all of the end-of-run work, in this order:
  model Stop (the final scanout sample, the proof file, the PASS/FAIL line,
  the JSONL `finish`), clock shutdown (cancels the host timer), DumpSnapshot
  for `--dma-snapshot-dir`, the proof fallback, the
  `frontend done passed=... irq raised=...` line, and closing the JSONL
  file. No `atexit`/ProcessExit handlers are used (QEMU runs those before its
  exit notifier). After stop, accesses are ignored by the model.
- **JSONL** (`--trace-jsonl`). The format is that of `models/gpu/Vfu/Jsonl.fs`
  and `harness/reference/README.md`: one lock and one seq counter for access
  events and the model's `IEventSink` events, a flush per line, and `t` in
  host-monotonic seconds since create. There are two differences from the
  vfio-user trace:
  - `cfg_read` is recorded only for reads the model handles. QEMU answers the
    others, and their value never reaches the library.
  - There is one `dma_map` per RAM region at start, and no
    `dma_unmap`/`version`/`irq-info` events.
- **Logging.** Lines go to fd 2 through `write(2)` (`DirectPInvoke`, so libc
  is not `dlopen`ed). The model's own lines keep the `[vfio-fakegpu]`
  prefix that the harness greps for. System.Console is not used, so
  .NET's terminal and signal setup never runs inside QEMU. A `FileStream`
  on fd 2 is not used either: when stderr is a regular file, it `pwrite`s at
  its own offset and overwrites QEMU's lines.

## Runtime footprint

Measured in `host_test`:

- `dlopen` takes about 0.3 ms, the first call (runtime init) 2 to 4 ms, and
  `fakegpu_create` about 0.2 ms.
- RSS grows by about 5.5 MB.
- The runtime adds one thread (the finalizer), and the process stays at 2
  threads. Workstation, non-concurrent GC is used, so there is no
  background GC thread.

## NativeAOT caveats

- **F# printf does not work under NativeAOT** when a hole has a value type
  (`sprintf "%d"`, `%x`, `%08x`, `%.3f`, `failwithf`, `eprintfn`). It
  compiles, then at runtime throws
  `NotSupportedException: MakeGenericMethod_NoMetadata ... CaptureFinal1[Int32]`.
  The first build failed exactly there: the PASS line, the proof file,
  DumpSnapshot, `--trace-access` and the pipe-on log line all threw. Core
  now uses untyped interpolation (`$"...{x}...{v:x8}"`), and those calls
  work. They still go through the printf engine (as `%P()` holes over
  `obj`), but the shared reference-type instantiations exist, so nothing
  throws. **Do not reintroduce `sprintf`/`failwithf`/`%d`-typed holes in
  Core**: the `dotnet publish` warnings won't show it, only a runtime test
  will (`host_test` + `run_linux_probe.sh` exercise every log line on the
  Linux path).
- `%A` and record/union `ToString()` (compiler-generated `%+A`) use
  reflection. They are never called on the hot paths, and JSONL fields are
  primitives.
- The remaining publish warnings (IL2055/2060/2067/2070/2072/2075/2080,
  IL3050) are all inside FSharp.Core: the printf engine, `%A`'s
  `StructuredPrintfImpl`, and `FSharp.Reflection`. They are reachable only
  through the code above.
- F# emits FS0202 ("attribute unsupported") for `[<UnmanagedCallersOnly>]`
  (suppressed in the fsproj). The attribute is still emitted, and ILC
  exports the methods (see `nm -D`). The F# compiler does not check the UCO
  rules, so keep entry points static, non-generic and blittable (no `bool`
  or `string` parameters).
- Host function pointers are called through
  `Marshal.GetDelegateForFunctionPointer<T>` on `[<UnmanagedFunctionPointer(Cdecl)>]`
  delegates with blittable signatures. ILC pregenerates these stubs, and they
  work under NativeAOT. F# has no `delegate* unmanaged` calli syntax.
