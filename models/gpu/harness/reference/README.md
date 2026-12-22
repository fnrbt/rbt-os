# Linux i915 reference capture (Python backend)

This is reference data from `scripts/fake_gpu_vfio_user.py`, running the
canonical Linux i915 probe from `docs/intel_roadmap.md`. It is what the F#
backend gets compared against.

## Files

| File | What |
|---|---|
| `linux_i915.jsonl` | Lossless event trace (`--trace-jsonl`) of the run (~442k events, 42 MB) |
| `backend.log` / `qemu.log` | Backend stdout and guest serial log of the same run |
| `checksum.txt` | PASS line and the results of all three capture runs |
| `dma/` | `--dma-snapshot-dir` output taken at PASS time (see below) |
| `nondeterministic_regs.txt` | Registers whose **read** values differed between 3 runs of the same backend |
| `nondeterministic_writes.txt` | Registers whose **written** values (from Linux) differed between the 3 runs |

## How it was captured

Host kernel note: the roadmap kernel `6.17.0-22-generic` is no longer
installed on this host, so the capture uses **`KVER=7.0.0-48-generic`**. On 7.0,
the KMS plane (pipe A, plane 1, GGTT 0x302000) is enabled from about 99 s to
about 137 s of guest time. After that, Linux disables it, and the backend's
finish-time sampler falls back to the DMA signature scan, which gives
checksum `0xd74884f8`. At **`TIMEOUT=120`** the run ends inside that window and
reproduces the roadmap result exactly:

```text
[vfio-fakegpu] i915 scanout finish pipe=A plane=1 ggtt=0x302000 size=1024x768 stride=4096 tile=linear fmt=0x4000000 checksum=0xab171509 samples=4096
[vfio-fakegpu] PASS saw_flush=False saw_pixels=True checksum=0xab171509 samples=4096
```

All 3 capture runs passed with `0xab171509` in 122.8 s each.
`models/gpu/harness/run_linux_probe.sh` defaults to `KVER=7.0.0-48-generic`. It
uses 6.17.0-22 if that kernel is present. The `TIMEOUT` dependency is gone
now; see the acceptance section below.

Capture command (each run writes only under `models/gpu/runs/<name>/`, never
`/tmp`):

```sh
R=models/gpu/runs/D-fin1
WORKDIR=$R TRACE_JSONL=$PWD/$R/trace.jsonl DMA_SNAPSHOT_DIR=$PWD/$R/dma \
  models/gpu/harness/run_linux_probe.sh
```

## JSONL trace format (`--trace-jsonl PATH`)

The trace has one JSON object per line and is flushed after every line. It
does not depend on `--trace-access`, `--trace-limit` or repeat collapsing.
`seq` is a global counter that is assigned under a lock, so events from the
vfio-user thread, the vblank thread and timers are totally ordered. `t` is
seconds since the backend started (monotonic clock).

These are the core events. Track B consumes them, so their field names are
fixed:

```json
{"seq":N,"t":secs,"ev":"read"|"write"|"cfg_read"|"cfg_write","region":R,"off":O,"len":L,"val":"<hex bytes, little-endian, as transferred>"}
{"seq":N,"t":secs,"ev":"irq","index":I,"vector":V}
{"seq":N,"t":secs,"ev":"dma_map","iova":A,"size":S,"file_offset":F,"flags":X,"mmap":true}
{"seq":N,"t":secs,"ev":"dma_unmap","iova":A,"size":S}
```

* `region` is the VFIO region index: 0 to 5 are BARs, 7 is PCI config.
* Reads record the bytes the backend **returned**. The event is written after
  the value is computed.
* Writes are recorded **before** their side effects run, so an IRQ caused by a
  write comes after it in `seq`.
* `irq` is emitted only when the eventfd write succeeds. `vector` is the MSI
  subindex.
* Framebuffer and aperture traffic is recorded in full. In this run it is BAR2
  (the GMADR aperture): about 422k 8-byte zero writes from fbcon clears, plus
  1040 reads. The trace stays at about 42 MB, so it is not hashed. Optional:
  `--trace-jsonl-hash-over N` replaces `val` with `"sha256":...` (keeping
  `len`) for any access longer than N bytes. The default is -1, which means
  never.

The trace also contains these additional events. Consumers should ignore any
`ev` they don't know:

| ev | fields | why |
|---|---|---|
| `dsb_exec` | `pipe,id,head,tail,reason,data` (hex of the DSB buffer read via GGTT) | On kernel 7.0, plane programming goes through DSB buffers in guest RAM, which an MMIO-only trace cannot reproduce |
| `dsb_gosub` | `head,tail,data` | Nested DSB buffer |
| `dsb_mmio` | `region,off,len,val` | Each register write applied by DSB execution |
| `vblank` | `pipe,irq` | One per vblank-thread tick per active pipe: PIPEDSL, PIPEFRAME and PIPEFRAMEPIXEL were advanced; `irq` says whether the IIR, INT_CTL and MSTR chain was raised (the `irq` event follows) |
| `sample` | `kind` (`plane`, `ggtt-signature` or `dma-signature`), `reason,checksum,samples`, plus `ggtt`/`ram`/`len` | Where the PASS pixels came from |
| `reset` | | `VFIO_USER_DEVICE_RESET` (BARs reinitialised) |
| `finish` | `passed,checksum,samples` | Final verdict, always the last line |

## DMA snapshot (`--dma-snapshot-dir DIR`)

The snapshot is written in `_finish` after the final scanout sample and before
the DMA maps close.

* `snapshot.json` contains:
  * `ggtt`: GGTT page number → guest-physical page, for every PTE written
  * `pages_phys`: the order of pages in `ggtt_pages.bin`
  * `planes`: per-plane register state, including `scanout_file`
  * `sample_source`: the same content as the `sample` event
  * `signature_hits`: every FSC signature found by the DMA scan
  * `ram_dumps`: 20 KiB windows of RAM around the sample source and each
    signature hit. These are dumped even when the hit is not GGTT-mapped, which
    covers the case of the 0x5000000 DMA-scan sample.
  * `dma_maps`
* `ggtt_pages.bin` holds every distinct GGTT-referenced page (4 KiB each),
  concatenated in `pages_phys` order. There are 2388 pages, about 9.8 MB.
  `--dma-snapshot-max-pages` caps the count; the default is 16384.
* `scanout_<pipe><plane>.bin` is the full `stride*height` scanout of each
  enabled plane, read through the GGTT.

The checksum can be reproduced offline. Verified: this gives `0xab171509` for
all 3 runs.

```python
from fake_gpu_vfio_user import sample_checksum   # scripts/ on sys.path
data = open("dma/scanout_A1.bin", "rb").read(65536)  # linear: min(max(stride*16, 4096), 256K)
print(hex(sample_checksum(data, 0, len(data))[0]))   # 0xab171509
```

## Nondeterminism (3 runs of the Python backend)

* **Reads** (`nondeterministic_regs.txt`):
  * Forcewake acks: `0xd50`, `0xd58`, `0xd70`, `0xd84`, `0x130044`. They
    depend on i915's delayed forcewake release timer.
  * `DE_PIPE_IMR(A)` (`0x44404`).
  * `PIPEFRAME(A)` (`0x70040`, advanced by the vblank thread).
  * `GEN11_GFX_MSTR_IRQ` (`0x190010`).
  * Every other register's read-value sequence is identical across the
    3 runs.
* **Writes** (`nondeterministic_writes.txt`):
  * Forcewake requests: `0xa188`, `0xa278`, `0xa540`, `0xa548`, `0xa560`.
  * `GEN11_DISPLAY_INT_CTL`, `DE_PIPE_IMR(A)` and `GEN11_GFX_MSTR_IRQ`.
* **GGTT PTE writes** carry guest-physical addresses, which vary from run to
  run. `tracediff.py` compares only the flag bits [11:0] unless you pass
  `--ggtt-exact`.
* **Write order** differs between runs (8 to 11 hunks) because i915 runs
  engine init asynchronously. The set of distinct (register, value) writes is
  identical across runs.
* Event counts vary slightly: irq 426/429/449 and vblank ticks about 10.5k.

## Acceptance: strict verdict, independent of when the run ends

Root cause of the ~137 s plane disable: `drm_kms_probe` exits after its 5 s
hold. Closing its DRM fd runs `drm_fb_release()`, which removes the
framebuffer that is still being scanned out. That queues an atomic commit
that disables plane 1A (the "[PLANE:34:plane 1A] commit wait timed out" at
~135 s, then the DSB writes PLANE_CTL=0 and PLANE_SURF=0 at ~137 s). The
dropped DRM master then triggers the fbdev restore. Every commit waits 10 s
on the previous commit's missing flip_done, so the disable lands about 20 s
after the program exits.

Fix (no backend change, no kernel patch):
* `drm_kms_probe` with hold < 0 (`HOLD_DISPLAY=1`) keeps its fd open forever
  and writes `/kms_ready` with `flip=<status>`.
* The init script waits for that marker, dumps the full dmesg
  (`DUMP_DMESG_END=1`), prints `[probe] done`, and ends the VM with sysrq-b.
  That is an immediate reset with no device shutdown, so i915 never tears down
  the display, and QEMU exits because of `-no-reboot`.
* The backend's normal finish-time sample then sees the live plane.

Result: the run ends by itself at about 112 s. `TIMEOUT` (default 400) is only
a safety limit.

`run_linux_probe.sh` enables both settings by default and returns the exit
status of `linux_verdict.py`. `VERDICT=strict` is the default; it fails on
WARN/Call Trace, BUG, GT wedged, IIR-not-zero, flip_done/commit-wait/other
timeouts, pipe-state mismatch, Atomic update failure, any other `*ERROR*`,
kms ioctl failures, and a missing or incorrect checksum. A strict pass also
requires the checksum to come from an enabled plane, not the DMA-signature
fallback. `VERDICT=lenient` checks the checksum only. The expected checksum
is 0xab171509 (buffer 1). If the guest reports that the page flip was
delivered, it is 0x17c9f800 (the flip buffer).

`verdict_baseline.txt` holds the current strict complaint list for both
backends (to-do list for model fidelity).

Note: `linux_i915.jsonl` was captured before the hold mode existed, with
`HOLD_DISPLAY=0` and `TIMEOUT=120`. When you run `tracediff` against it,
capture the candidate with `HOLD_DISPLAY=0 DUMP_DMESG_END=0 TIMEOUT=120` so
both traces end the same way. Otherwise expect differences in the tail only.

## In-QEMU model (`BACKEND_MODE=inqemu`)

`BACKEND_MODE=inqemu` runs `models/gpu/qemu/prefix/bin/qemu-system-x86_64`
(override with `QEMU_BIN`) with no vfio-user socket and no backend process.
The device line is
`-device {"driver":"fsc-intel-gpu","model":MODEL_SO,"args":"<flags>"}`:

* `<flags>` is the same flag list the external backend gets, minus
  `--socket`, and includes `--trace-jsonl`, `--dma-snapshot-dir`,
  `--seed-state` and `--dump-state` when `TRACE_JSONL`, `DMA_SNAPSHOT_DIR`,
  `SEED_STATE` or `DUMP_STATE` are set. `INQEMU_ARGS_OVERRIDE` replaces the
  whole list, for example for Q's stub model, which rejects unknown flags.
* `MODEL_SO` defaults to track N's
  `models/gpu/Native/bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so`.
* The device JSON is saved as `WORKDIR/device.json` and the full QEMU command
  as `WORKDIR/qemu-cmdline.txt`.
* QEMU's stderr, which carries the model's `[vfio-fakegpu] ...` lines and
  QEMU's own messages, becomes `WORKDIR/backend.log`. That is the file
  `linux_verdict.py` reads.
* `linux_verdict.py` has a `backend_error` category for `qemu-system-x86_64:`
  errors, tracebacks and model load errors. QEMU `info:` lines are ignored.

```sh
BACKEND_MODE=inqemu models/gpu/harness/accept_linux.sh            # ~20 s, strict PASS with N's model
BACKEND_MODE=inqemu SEED_STATE=$PWD/models/gpu/harness/reference/seed_gop_1024x768.json models/gpu/harness/accept_linux.sh
```

### Guest time and determinism (TCG only)

`/dev/kvm` is not accessible here, so every run uses TCG. Without `-icount`,
the guest's virtual clock follows host time, and timing-dependent paths
(vblank, the timeouts) vary from run to run.

* `ICOUNT=shift=auto` passes `-icount shift=auto`. It works with this guest
  (strict PASS in 32 s), but `auto` adapts to host speed, so it is **not**
  deterministic.
* For **bit-reproducible runs**, use all three of these settings. With them,
  two runs produced identical JSONL traces (404,379 events, comparing
  everything except `t`/`seq`) and identical guest dmesg timestamps, with a
  strict PASS in 23 s:
  * a fixed `ICOUNT="shift=1,sleep=off"`;
  * `QEMU_RTC="base=2026-01-01T00:00:00,clock=vm"`, so the RTC/wall clock does
    not come from the host;
  * `REPRODUCIBLE_INITRD=1`: sorted cpio, mtime 0, `gzip -n`. Without it every
    run builds a different initrd, and the size difference alone shifts early
    boot timing.

```sh
REPRODUCIBLE_INITRD=1 QEMU_RTC=base=2026-01-01T00:00:00,clock=vm ICOUNT=shift=1,sleep=off \
  BACKEND_MODE=inqemu models/gpu/harness/accept_linux.sh
```

* With `shift=1,sleep=off` alone, runs still diverge at about 0.02 s of guest
  time because of the initrd and RTC differences.
* `-icount` needs TCG. Pass `QEMU_ACCEL=tcg` explicitly if KVM ever becomes
  available.

**Default since 2026-12-14: in-QEMU strict runs use
`ICOUNT=shift=1,sleep=off` and `HW_LINT=1`.** Opt out with `ICOUNT=off` or
`HW_LINT=0`. The vfio-user mode keeps both off.

Why icount: without it, guest time follows the host clock, so the model's
host-side cost per register access shows up as guest time inside i915's
vblank-evasion window. This was measured with seeded in-QEMU runs
(`SEED_STATE=seed_gop_1024x768.json`, `EXTRA_MODEL_ARGS="--stolen-mb 64"`,
`--hw-lint`, `--frame-dump-dir`), with 8 runs in parallel and both arms
interleaved. The icount runs used a different RTC base each time.

| arm | strict FAIL | failures |
|---|---|---|
| no icount | 3 / 42 (7 %) | all "Atomic update failure" |
| `-icount shift=1,sleep=off` | 0 / 40 | none |

A guest run takes about 21 s with icount and about 19 s without.

Other pass-throughs:
* `EXTRA_MODEL_ARGS` adds model flags, word-split.
* `FRAME_DUMP_DIR` passes `--frame-dump-dir`.
* `KERNEL_APPEND` adds to the guest command line.
* `--stolen-mb N` without `--stolen-base` (in-QEMU mode): the harness adds
  `--stolen-base` at the top of below-4G RAM minus N MiB. That is the layout
  of real Intel platforms, which put DSM directly below TOLUD.
  * On `pc`, all RAM is below 4G when `MEMORY` is under 3584 MiB. Otherwise
    the low part is 3072 MiB.
  * With the harness's 768 MiB and 64 MiB of stolen memory, the base is
    0x2c000000.
  * QEMU's device reserves the range in e820, so the guest sees
    `[0x2bfe0000-0x2fffffff] device reserved` (merged with the firmware's
    ACPI area just below it). No RAM is hidden and no QEMU warning appears.
  * The old `memmap=NM$0x20000000` workaround is now opt-in with
    `STOLEN_MEMMAP=1`. It stays the default in vfio-user mode, which has no
    e820 reservation.
* `models/gpu/Native/run_linux_probe.sh` supports the same variables plus
  `ICOUNT` and `QEMU_RTC`.
* Verified with 5 seeded strict runs using `--stolen-mb 64` and the default
  icount and hw-lint: 5/5 PASS.

## Tools

```sh
# acceptance (exit 0 iff strict verdict passes; VERDICT=lenient = checksum only); runs under models/gpu/runs/accept-*
BACKEND_CMD=/path/to/fsharp-fakegpu models/gpu/harness/accept_linux.sh
models/gpu/harness/accept_python.sh            # same, Python backend baseline

# with a trace, to diff against the reference
BACKEND_CMD=... TRACE_JSONL=$PWD/models/gpu/runs/fs.jsonl models/gpu/harness/accept_linux.sh
python3 models/gpu/harness/tracediff.py diff models/gpu/harness/reference/linux_i915.jsonl \
    models/gpu/runs/fs.jsonl --skip-region 2
python3 models/gpu/harness/tracediff.py stats models/gpu/runs/fs.jsonl
python3 models/gpu/harness/tracediff.py nondet run1.jsonl run2.jsonl run3.jsonl [--writes]
python3 models/gpu/harness/linux_verdict.py models/gpu/runs/<run> [--lenient] [--examples] [--json out.json]
```

`BACKEND_CMD` gets exactly the argument list the Python backend gets,
including `--trace-jsonl` and `--dma-snapshot-dir` when `TRACE_JSONL` or
`DMA_SNAPSHOT_DIR` is set. The value is word-split, so
`"python3 /abs/fake_gpu_vfio_user.py"` works.
