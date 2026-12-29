# harness/multi: one QEMU boot, many devices

```sh
harness/multi/multi.sh [--mode linux|os|both] [--require-all] [--machine q35|pc] DEV[:ARG]...
harness/multi/multi.sh --mode both gpu:gop_1024x768 nvme ahci xhci-kbd nic touchpad
```

`multi.sh` builds one QEMU command line (q35 + OVMF by default) with every
listed device at its fixed PCI slot. It then runs two boots:

* **linux**: boots the host's kernel (`/boot/vmlinuz-$KVER`, cached in
  `models/gpu/runs/.kernel/`) with one busybox initrd. The initrd holds the
  modules (with their dependencies and firmware) and the `guest.sh` of every
  device. Each `guest.sh` runs in turn, then the full dmesg is dumped.
* **os**: boots the OS on the same devices. Pass `OS_EFI` or use the build
  service's pinned EFI; the OS phase fails if neither is available.

The two boots run in parallel. The OS boot ends early once every device's
`dev_os_done` regex has appeared in its log (see below). Every run directory
gets `result.txt` (`rc=N` plus the summary line) for the build service's
pruner.

After each boot, every device's hook judges the result. A boot-wide check
(`linux-kernel` / `os-kernel`) also runs:

* `linux-kernel` fails if the guest init did not finish, if dmesg is
  incomplete, if an insmod failed, if any WARN / BUG / Oops / panic / Call
  Trace is not claimed by a device (see `DEV_KSITE` below), or if QEMU printed
  errors.
* `os-kernel` fails on `KERNEL PANIC`, if the PCI scan never finished, or on
  QEMU errors.

Use `--mode both --require-all` for a Linux/OS comparison. Every named
device and both kernel checks must pass; an unavailable hook, skipped check
or missing result fails the run. This requires coverage, not identical guest
output: each device hook still defines the evidence it checks. Omit
`--require-all` for discovery runs where some devices may be unavailable.

Results are in `<run>/summary.txt`: one PASS / FAIL / SKIP line per mode and
device, then `MULTI: PASS|FAIL|SKIP`. The exit status is 0 for PASS (SKIPs
allowed), 1 for any FAIL, and 77 if no device ran. The run directory
(`WORKDIR`, default `models/gpu/runs/multi-<ts>-<pid>`) has this layout:

```
summary.txt  hooks/ (snapshot of the hooks used, sources.txt)
linux/ serial.log qemu-stderr.log qemu-cmdline.txt dmesg.txt kernel-check.log initrd/
linux/<dev>/ guest.log check.log prepare.log + anything the hook writes
os/    serial.log qemu-stderr.log qemu-cmdline.txt kernel-check.log efi-path.txt esp/
os/<dev>/   check.log prepare.log + hook files
```

`check_all.sh` runs `multi-quick` (every device, q35, both modes). In the
`full` tier it also runs `multi-pc`, `multi-dual`, `multi-4k`,
`multi-storage`, `multi-nic` and `multi-touchpad`. A device without a hook, or
whose model is not built, is a **SKIP**, not a failure.

Env:

| variable | default | meaning |
|---|---|---|
| `MEMORY` | 1024 | guest RAM in MiB |
| `TIMEOUT` | 300 | Linux boot time limit in seconds |
| `OS_TIMEOUT` | 90 | OS boot time limit in seconds; the OS never powers off, so the timeout is the normal end |
| `GUEST_TIMEOUT` | 150 | guest time limit for each `guest.sh`, in seconds |
| `ICOUNT` | `shift=1,sleep=off` | QEMU icount setting; `off` disables it |
| `KVER` | | guest kernel version |
| `QEMU_BIN` | `models/gpu/qemu/prefix` | QEMU binary |
| `OS_EFI` | | OS EFI to boot |
| `EXTRA_QEMU_ARGS` | | extra QEMU arguments |
| `KERNEL_APPEND` | | extra kernel command line |
| `USE_BUILD_SERVICE` | 1 | set to 0 to skip the `tools/build/b run` pinning |

`tools/build/b run` scales the host wall-clock budgets `TIMEOUT` and `OS_TIMEOUT`
by `B_TIME_SCALE` on a loaded host. `GUEST_TIMEOUT` and QEMU virtual time are
unchanged.

Nothing goes to `/tmp`.

## Fixed PCI slots (q35 root bus)

| slot | device | hook |
|---|---|---|
| 00:02.0 | Intel GPU (`fsc-intel-gpu`) | `harness/multi/devices/gpu` |
| 00:04.0 | NVMe (QEMU `nvme`) | `harness/multi/devices/nvme` |
| 00:05.0 | reserved: I226 NIC (track I) | `models/nic/multi/nic` |
| 00:06.0 | virtio-net (QEMU `virtio-net-pci`, own user-net 10.0.4.0/24; OS driver drivers/network/vnet.fs, track N2) | `models/nic/multi/vnet` |
| 00:07.0 | RTL8125B 2.5GbE NIC (fakenic rtl8125 model, own user-net 10.0.3.0/24; track N2) | `models/nic/multi/nic2` |
| 00:14.0 | xHCI + USB keyboard (QEMU `qemu-xhci`, `usb-kbd`) | `harness/multi/devices/xhci-kbd` |
| 00:15.0 | reserved: LPSS I2C controller + touchpad (track T) | `models/hid/multi/touchpad` |
| 00:1f.2 | ICH9 AHCI (built into q35; on pc an `ich9-ahci` at 00:1f.0) | `harness/multi/devices/ahci` |

A device that is not in the table picks a free slot and adds it here. Two
devices claiming the same slot both fail.

### Interrupts and ACPI (from track Q's `fsc-pci-model`)

* **INTx routing.** On q35, slot `s` pin A goes to GSI `20 + s % 4`. GSIs
  16-19 are used only by slots 25-31: AHCI and SMBus sit on 16. The plan
  above gives 02.0 → 22, 04.0 → 20, 05.0 → 21, 06.0 → 22 (shared with 02.0; the OS driver uses MSI-X), 07.0 → 23, 14.0 → 20, 15.0 → 21, and
  1f.2 → 16, so **GSI 19 stays free**.
* **Touchpad aux interrupt.** The touchpad's `aux-gsi` is **19 on q35** and
  **20 on pc**. pc routes PCI INTx through PIRQ GSIs 10/11, so 20 is free
  there. The device refuses to start if its aux GSI collides with a PCI
  INTx, so do not add devices at slots 25-31 that use PIRQ D.
* **ACPI node.** The touchpad's SSDT (`-acpitable file=...`, built per run
  in `dev_prepare`) describes the I2C child under QEMU's
  `\_SB.PCI0.S<devfn hex>` node. Slot 15.0 has devfn 0xa8, so the node is
  `\_SB.PCI0.SA8`. Whether OVMF installs the `-acpitable` SSDT is not yet
  verified; track T is checking.
* **Multiple instances.** Several `fsc-pci-model` instances coexist, each
  with its own state, timer, netdev, aux line and log. A second instance of
  the same `.so` gets a private copy automatically (`isolate=on|off`
  forces it either way).
* **Per-instance logs.** Give every instance `"log": "$DEV_DIR/model.log"`
  so its log lands in its own device directory. QEMU's own messages are
  prefixed `type[id]`.
* **NIC.** Pair the device with its own netdev: `-netdev user,id=mnic0`, then
  `-device {"driver":"fsc-pci-model",...,"netdev":"mnic0","mac":"52:54:00:12:34:05"}`.

## Hook interface (what a device track provides)

A hook is a directory named after the device. multi.sh finds `DEV` in one of
two places:

* `harness/multi/devices/DEV/` for the stock QEMU devices and the GPU
* `models/<track>/multi/DEV/` or `<top-level dir>/multi/DEV/` for track-owned hooks, for example
  `models/nic/multi/nic/` and `models/hid/multi/touchpad/`

Exactly one match is allowed. The hook directory, plus any `_*.sh` helpers
next to it, is copied into the run directory before use. The hook needs two
files.

### `host.sh` (required, bash; sourced in a subshell for each call)

Variables (optional):

* `DEV_SLOT=05.0`: the device's PCI slot (`SS.F`). It is exported to the
  functions as `DEV_ADDR`, with `DEV_PCI=0000:00:SS.F`.
* `DEV_KSITE='igc'`: a regex matching this device's kernel splats (WARN/BUG
  lines, Call Trace context). A matching splat no longer fails
  `linux-kernel`; this device's `dev_linux_check` must judge it instead.

Functions. Every one is optional except `dev_qemu_args`.

| function | output / status |
|---|---|
| `dev_check_available` | Status 0 if the device can run. Otherwise print the reason and return non-zero: the device is **SKIP**, for example when the model `.so` is not built. |
| `dev_prepare` | Host-side setup (images, test binaries, ACPI tables) under `$DEV_DIR`. Status 0 is OK, 77 is SKIP, anything else is FAIL. |
| `dev_qemu_args` | QEMU arguments, **one argument per line**, for example `-device` then `{"driver":"fsc-pci-model",...,"addr":"05.0"}`, `-acpitable` then `file=$DEV_DIR/ssdt.aml`, and `-drive` / `-object` pieces. |
| `dev_os_qemu_args` | As `dev_qemu_args`, for the OS boot. Defaults to `dev_qemu_args`. |
| `dev_kmods` | Linux modules to load, one per line, as modprobe names. Dependencies and firmware are added automatically; built-in modules are skipped. |
| `dev_kmod_args` | Module options, one line per module: `MODULE opt=val ...`. |
| `dev_kernel_append` | Extra kernel command-line words. |
| `dev_files` | `SRC DST` lines: copy host file SRC into the initrd at DST (relative to `/`). |
| `dev_linux_check` | After the Linux boot: judge the device. Print findings; the **last line is the summary**. Status 0 is PASS, 77 is SKIP, anything else is FAIL. |
| `dev_os_done` | One ERE: the OS serial-log line after which `dev_os_check` can decide (success or definitive failure). The OS phase stops QEMU 2 s after every device's regex has matched, or at once on a panic. After `OS_READY_RE` matches (by default `[RBT] dispatch` or `[fsc] Ready.`), it waits at most `POST_READY_MAX` (10 s) for missing markers. `OS_TIMEOUT` is only a backstop. Devices without `dev_os_done` use `OS_READY_RE`. Give one if your driver finishes later, asynchronously. |
| `dev_os_env` | Workaround knob: `KEY=VAL` lines applied to the OS run when this device is in the set. Allowed keys: `ICOUNT` (`off` wins; disagreement means off), and `OS_TIMEOUT`, `POST_READY_MAX`, `DONE_GRACE` (the largest wins). Every use is logged (`os/os-env.txt` and the `os-kernel` note). Example: the touchpad needs `ICOUNT=off` and `POST_READY_MAX=60` until the OS halts the CPU when idle. |
| `dev_os_check` | Same, after the OS boot, for example by grepping the OS log for the driver's lines. Return 77 while the OS has no driver for the device. |

Environment available to every function:

| variable | meaning |
|---|---|
| `DEV`, `DEV_ARG` | device name, and the text after `:` in `DEV:ARG` |
| `DEV_DIR` | this device's output directory for the current mode |
| `DEV_HOOK_DIR` | the snapshot copy of the hook |
| `MODE` | `linux` or `os` |
| `MACHINE` | `q35` or `pc` |
| `MEMORY`, `LOW_RAM_MB` | RAM in MiB, and how much of it lies below 4G (put stolen-memory-like carve-outs at its top) |
| `ROOT` | repository root (the build service's shadow root in pinned runs) |
| `RUN` | the run directory |
| `QEMU_BIN`, `KVER`, `ICOUNT` | QEMU binary, guest kernel version, icount setting |
| `SERIAL_LOG`, `QEMU_STDERR`, `DMESG` | the mode's logs. QEMU stderr is shared by all in-QEMU models: tag your model's lines and grep them into `$DEV_DIR`. |
| `DEV_GUEST_LOG` | this device's `guest.sh` output (Linux mode) |

### `guest.sh` (optional, busybox sh, Linux boot only)

It runs as `sh guest.sh check` after every module is loaded and has had 4 s
to settle. The devices run one at a time, in command-line order, each under
`timeout $GUEST_TIMEOUT`.

* Environment: `DEV`, `DEV_ARG`, `DEV_PCI`.
* Available: busybox applets, `/sys`, `/proc`, `/dev` (devtmpfs), and the
  files from `dev_files`.
* Its stdout and stderr become `$DEV_GUEST_LOG`, ending with
  `@@multi end DEV rc=N`.
* Print clear result lines (for example `MULTI-NIC OK ...` /
  `MULTI-NIC FAIL ...`) for `dev_linux_check` to grep. That host-side
  function makes the PASS/FAIL decision, not the guest's exit code.
* Do not power off the guest or leave the console unusable. A background
  process may keep running; the GPU's KMS hold does this.

### Minimal example (`models/nic/multi/nic/`)

```bash
# host.sh
DEV_SLOT=05.0
DEV_KSITE='igc'
NIC_SO="$ROOT/models/nic/bin/libfakenic_model.so"
dev_check_available() { [[ -r $NIC_SO ]] || { echo "no $NIC_SO"; return 1; }; }
dev_qemu_args() {
    printf '%s\n' -netdev user,id=mnic0 -device
    python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-pci-model","model":sys.argv[1],
        "netdev":"mnic0","mac":"52:54:00:12:34:05","log":sys.argv[3],"romfile":"","addr":sys.argv[2]}))' \
        "$NIC_SO" "$DEV_ADDR" "$DEV_DIR/model.log"
}
dev_kmods() { echo igc; }
dev_linux_check() {
    grep -q 'MULTI-NIC OK' "$DEV_GUEST_LOG" || { echo "guest: no link"; return 1; }
    ! grep -aEi 'igc.*(error|timeout|reset)' "$DMESG" || { echo "igc errors in dmesg"; return 1; }
    echo "igc up, link OK"
}
dev_os_check() { grep -aq '\[I226\]' "$SERIAL_LOG" || { echo "no OS driver yet"; return 77; }; ...; }
```

```sh
# guest.sh
for i in $(seq 30); do
  for n in /sys/class/net/*; do
    [ "$(readlink -f $n/device)" = "/sys/devices/pci0000:00/$DEV_PCI" ] && ip link set $(basename $n) up &&
      echo "MULTI-NIC OK $(basename $n)" && exit 0
  done; sleep 1; done
echo "MULTI-NIC FAIL no netdev at $DEV_PCI"; exit 1
```

## Build service

Run outside a pinned run, multi.sh re-executes itself under
`tools/build/b run` (B_PINS `fsc so qemu efi`). The GPU model `.so`, QEMU
and the OS EFI are then immutable, content-hashed builds, and the scripts
are snapshotted; `pins.txt` in the run directory records them. Device
models built elsewhere (fakenic, fakehid) are used from their own paths
until the build service learns their components. Hooks are always
snapshotted into `<run>/hooks/`.
