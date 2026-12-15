# fakegpu: an emulated Intel GPU for testing fsc's OS and Linux i915

`fakegpu/` emulates an Intel display GPU (Alder Lake-P, 8086:4680). Linux's
i915 driver must accept it as if it were real hardware, and the fsc OS
driver (`os/gpu_intel.fs`) is developed against it. The device model is
written in F#. It runs inside QEMU, which loads it as a shared library.

## Map

| dir | what |
|---|---|
| `Core/` | Device model library (`FakeGpu.Core`): registers, GGTT, display pipes and planes, DSB, IRQs, AUX/EDID/GMBUS, GT, scanout, lint, state seed/dump, frame dumps. `Core/Tests` holds its unit tests. `Core/Replay` replays JSONL traces. |
| `Native/` | Core compiled with NativeAOT into `libfakegpu_model.so`, which implements the C ABI `fakegpu_model.h`. `test/host_test.c` tests it without QEMU. `run_linux_probe.sh` is N's standalone Linux probe. See `Native/README.md`. |
| `qemu/` | QEMU 11.1.4 with the `fsc-intel-gpu` device that `dlopen`s the model (`build.sh` → `qemu/prefix/`). It also has a stub model and a smoke test. See `qemu/README.md`. |
| `Vfu/` | The older out-of-process frontend: a vfio-user server (via libvfio-user) around Core. It is used with `BACKEND_MODE=vfio-user`. |
| `native/` | libvfio-user build for `Vfu/` (`native/build.sh`). |
| `regs/` | `intel_regs.fs`, the register layouts the OS shares. `RegsCheck` verifies them against the bit positions in Linux i915. |
| `harness/` | Acceptance tests and tools; see below. `harness/reference/` holds the reference data: seeds (`seed_*.json`), golden OS images, the Python reference trace, and `README.md` with details. |
| `../harness/multi/` | Combined-device harness: one QEMU boot (Linux and fsc OS) tests the GPU, NVMe, AHCI, xHCI keyboard, NIC and touchpad together through per-device hooks. See `harness/multi/README.md`. |
| `runs/` | Everything the scripts produce, one directory per run (gitignored). Nothing is written to `/tmp`. |

## Main commands

```sh
# Regression gate: run before declaring a change good
fakegpu/harness/check_all.sh quick     # ~5 min
fakegpu/harness/check_all.sh full      # + every seed: OS matrix and seeded Linux runs

# Linux i915 must accept the device (strict: clean dmesg + correct scanout)
BACKEND_MODE=inqemu fakegpu/harness/accept_linux.sh
BACKEND_MODE=inqemu SEED_STATE=$PWD/fakegpu/harness/reference/seed_gop_1024x768.json fakegpu/harness/accept_linux.sh

# fsc OS takes over the display from a firmware (GOP) handoff, draws the demo,
# matches the golden image, then Linux takes over the OS's state
fakegpu/harness/accept_os.sh           # SEED_STATE=..., VARIANT=stolen|xtiled|ytiled

# One boot, many devices (Linux + OS; unbuilt device models are SKIP)
harness/multi/multi.sh --mode both gpu:gop_1024x768 nvme ahci xhci-kbd nic touchpad

# Inspect results
python3 fakegpu/harness/linux_verdict.py fakegpu/runs/<run> --examples
python3 fakegpu/harness/tracediff.py diff A.jsonl B.jsonl --skip-region 2

# Shared, cached, pinned builds and runs (tools/build/README.md)
tools/build/b run fakegpu/harness/accept_os.sh                   # run against pinned artifacts + script snapshots
tools/build/b path fsc ; tools/build/b path efi ; tools/build/b warm

# Rebuild pieces
(cd fakegpu/Native && dotnet publish -c Release -r linux-x64)   # model .so
fakegpu/qemu/build.sh                                            # QEMU + device
```

### `check_all.sh`

| tier | items |
|---|---|
| `quick` | `fsc-build` (the compiler, built from a snapshot of the current sources), `fsc-tests` (every `test_*.fsx`; `test_ptr32_uefi` (host port I/O) is expected to fail), `core-tests`, `regs-check`, `native-host`, `linux` (unseeded, strict, in-QEMU), `os-gop` (`accept_os.sh` on the GOP 1024x768 seed) |
| `full` | `quick`, plus for each `harness/reference/seed_*.json`: `os-<seed>` (`accept_os.sh`) and `linux-<seed>` (seeded strict Linux); every canonical seed is stolen-backed; plus `linux-q35` and `linux-q35-<seed>` (q35 + OVMF, BARs above 4G) for the gop_1024x768, dual-pipe edp1920x1080_dp2560x1440 and 4K edp_3840x2160 seeds |

How it runs:
* Items run in parallel, up to `JOBS` at a time (nproc/2 by default).
* A failed item is rerun once. A pass on the rerun shows as `PASS (retry)`,
  which means the item is flaky; `RETRY=0` turns the rerun off.
* `ONLY=regex` selects items.
* Logs go to `fakegpu/runs/check-<timestamp>/`: `summary.txt`, `<item>.log`,
  and one work directory per item.
* The exit status is 0 only if every item passes.

The published model `.so` and the QEMU prefix are tested as they are, and
their timestamps and hashes are recorded in `env.txt`. If your change touches
them, rebuild them first.

### Defaults worth knowing

* **QEMU and acceleration.** No `/dev/kvm` is available, so everything runs
  under TCG. In-QEMU runs use `-icount shift=1,sleep=off` by default, so
  guest time follows the instruction count and the model's host-side cost is
  invisible to the guest, as on real hardware. `ICOUNT=off` turns this off.
  Without icount, about 7% of runs show i915 "Atomic update failure".
* **Lint.** In-QEMU runs pass `--hw-lint` by default (`HW_LINT=0` turns it
  off). Any `HWLINT` finding fails the strict verdict.
* **Stolen memory.** `--stolen-mb N` is placed at the top of low RAM and
  reserved in e820 by the QEMU device.
* **Machine.** The default is `MACHINE=pc` (i440fx, SeaBIOS). `MACHINE=q35`
  uses q35 with a 64G 64-bit PCI hole and OVMF (`OVMF_FD`, default
  `/usr/share/ovmf/OVMF.fd`; the kernel is still passed with `-kernel`). The
  GPU's 64-bit BARs then land above 4G, as on a real platform.
  `EXTRA_QEMU_ARGS` passes extra QEMU flags through.
* **PCI address.** The GPU sits at 00:02.0 like a real Intel iGPU (`GPU_ADDR`,
  `""` = QEMU picks) and has no expansion ROM BAR (`romfile=""`).
* **Guest kernel.** The guest boots the host's `/boot/vmlinuz-7.0.0-48-generic`
  (copied once into `runs/.kernel/` with `sudo -n`) with a busybox initrd.
