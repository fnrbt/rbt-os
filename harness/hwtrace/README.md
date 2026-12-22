# hwtrace: real-hardware driver traces as an oracle for device models

Record what a Linux driver does with a real device: every register access,
config-space access and interrupt, with phase markers. Then compare our fake
device models against that trace. This directory has the tools and the first
reference trace, an Intel AX200 (iwlwifi, track X, 2026-12-14). Use it as the
template for the next device, for example an Intel GPU on a future test machine.

## Contents

| file | what |
|---|---|
| `vfio_trace.sh` | Runs **on the machine with the device**. Hands one PCI function to a throwaway KVM guest through vfio-pci, traces, then restores the host driver. Generic for any PCI device. |
| `mk_initrd.sh` | Builds a busybox initrd for the guest from a *profile* (modules, firmware, binaries, guest sequence). |
| `guest/iwlwifi.profile`, `guest/iwlwifi.sh` | Profile and guest sequence for iwlwifi: probe, firmware load, up, scan, down, unload. |
| `hwtrace.py` | Converts raw traces to the HWT1 format, scrubs them, and summarises / prints / diffs them. Also converts fake-model register logs into the same format. |
| `maps/iwlwifi.map`, `maps/gen_iwlwifi_map.py` | Register names (generated from the Linux headers). |
| `traces/*.hwt` | Scrubbed reference traces (repo-safe). |

## How a trace is taken

1. **Guest.** Use the same kernel and modules as the matching model oracle (here
   the host's 7.0 kernel, as in `models/wifi/harness/run_iwl.sh`), so the real and
   emulated traces come from the same driver code:
   ```
   bash harness/hwtrace/mk_initrd.sh ax200.cpio.gz harness/hwtrace/guest/iwlwifi.profile 7.0.0-48-generic
   ```
   The guest runs its sequence and writes `@@HWT <phase>-begin|done` markers to
   the serial port and to dmesg. It dumps dmesg and powers off. It never
   associates with a real network. Scan results stay inside the guest; only the
   BSS count is printed.
2. **Trace host.** Copy the kernel, initrd and `vfio_trace.sh` into a private
   work dir (for example `~/fsc-offload/<track>`), then run:
   ```
   TIMEOUT=240 bash vfio_trace.sh 25:00.0 $PWD/vmlinuz $PWD/ax200.cpio.gz $PWD/run1 2048
   ```
   * It refuses a device whose IOMMU group holds other functions.
   * It only changes things at runtime: `driver_override`, unbind, bind to vfio-pci, and the vfio modules if they were not loaded.
   * An EXIT trap undoes all of it, even on failure or timeout. It rebinds the original driver, clears the override, and unloads every module that the run loaded (`iommufd` included). Results go in `host.txt`.
   * QEMU options:
     * `x-no-mmap=on`: every BAR access traps.
     * `x-no-kvm-msi/msix/intx=on`: interrupts are routed through QEMU, so each one is traced.
     * `-trace` events: `vfio_region_*`, `vfio_pci_*_config`, `vfio_msi_interrupt`, MSI-X setup, resets, and `serial_write`. The guest's markers and console therefore share the trace clock.
3. **Back home.** Copy `runN/` into the track's scratch dir. Raw traces stay there.
   Then delete the work dir on the trace host, check `lspci -k`, `lsmod` and
   `ip link` against a snapshot taken before the run, and kill any leftover
   processes.
4. **Convert, scrub, commit.**
   ```
   hwtrace.py convert-vfio runN -o runN.hwt
   hwtrace.py scrub runN.hwt -o traces/<dev>_<fw>_<kernel>_<sequence>.hwt --mac <device MAC> --keep-msg '<driver>|@@HWT|Linux version'
   ```
   `scrub` replaces the MAC address wherever it appears: as text, and as 32-bit
   register words in both byte orders (OTP/strap registers). `--keep-msg` drops
   every guest console line except the driver's lines. Real scans see
   neighbours' SSIDs and BSSIDs, so never print scan results in the guest, and
   check the result before committing:
   `grep -iE '([0-9a-f]{2}:){5}|ssid' file`.

## HWT1 format

```
# HWT1 source=vfio device=0000:25:00.0 host_driver=iwlwifi
<t_us> <op> <space> <offset> <width> <value> [text]
1537.5 R bar0 0x8 4 0x340
1620.7 IRQ msi 0x3 - 0x24
1536.7 MARK - - - - probe-begin
```

* `op` is one of:
  * `R`/`W`: register access. `space` is `bar0..5`, `cfg`, or `prph`/`mem` after decoding.
  * `IRQ`: `offset` is the vector.
  * `MARK`: a guest phase marker.
  * `MSG`: a guest console line.
  * `EV`: an MSI-X/INTx/reset event.
* Times are in µs from the first event.
* Model traces from `convert-model` use the model's virtual time (QEMU `-icount`). Compare their *sequences*, not their absolute times.

Analysis commands:
* `summary`: per phase, the duration, operation counts, top registers, the longest polls, and the IRQs per vector.
* `seq`: the access sequence, with each poll (repeated reads of one register) folded into `POLL reg xN -> final [duration]`.
* `diff A B`: a unified diff of two folded sequences. Poll counts are ignored and values are kept.
* `--decode iwl`: rewrites iwlwifi's indirect windows (HBUS_TARG_PRPH_*, HBUS_TARG_MEM_*) as `prph`/`mem` accesses.
* `--map`: names registers.

For a new device family, add a decoder to `DECODERS` and a map file.

## First result: AX200 (cc-a0, fw 77) on Linux 7.0, versus the AX211 model

* **Reproducibility.** Two runs of probe, up, scan (21/22 BSS), down and unload. With polls folded, the register sequences differ only in:
  * DMA addresses (context-info base),
  * one GP_CNTRL bit-18 sample,
  * the number of RX interrupts during the scan.

  The trace is deterministic enough to diff against.
* **Volume.** The real device's datapath uses very little MMIO. The whole run made 277 MMIO reads and 448 writes, plus 79 interrupts. RX is driven by DMA'd closed-RB indexes (the ISR only writes AUTOMASK, plus the RX widx write). TX uses the WRPTR doorbell.
* **Timings.**

  | event | time |
  |---|---|
  | MAC clock ready after INIT_DONE | 0.6 ms (16 polls) |
  | MASTER_DISABLED after STOP_MASTER | ~0.04 ms |
  | ALIVE after UREG_CPU_INIT_RUN (no IML on 22000) | 45.6 ms |
  | probe | 224 ms |
  | `ip link up` (second firmware boot) | 194 ms |
  | scan | 2.7 s |
  | down | 24 ms |
  | unload | 57 ms |

The AX200 is a 22000-family discrete part: context-info gen2, no IML, its own
CRF/CNV id addresses. The AX211 model is so-a0/gf CNVi: context-info v2 (gen3)
and IML. The mechanisms they share are CSR power/clock handshakes, the
PRPH/MEM windows, NIC access, the MSI-X cause/mask/IVAR/automask block, the RX
free/used rings with WIDX_TRG, the TX WRPTR doorbell, the stop/reset sequence,
and the ALIVE HW cause. Comparison of `fakewifi` (AX211) with the AX200 trace,
on those shared mechanisms:

| # | mechanism | real AX200 | model before | status |
|---|---|---|---|---|
| 1 | MSIX_FH_INT_MASK_AD writable bits | writing 0xfffffff8 reads 0x2bfff8 (bits 0-15,16,17,19,21) | all 32 bits stored | **fixed**: only 0x2bffff stored |
| 2 | MAC_CLOCK_READY after INIT_DONE (cold) | ~0.6 ms | immediate | **fixed**: 0.6 ms from a cold request |
| 3 | MASTER_DISABLED after STOP_MASTER | ~40 µs | immediate | **fixed**: 30 µs |
| 4 | CSR_HW_IF_CONFIG_REG reset value | 0x18880000 (bits 19,23,27,28) | 0 | open: needs an AX211 sample (PCIe/PM-related bits, may differ on CNVi) |
| 5 | CSR_GP_CNTRL reset value | 0x08040000 (bit 18 set, clears once fw runs) | 0x08000000 | open: bit 18 is undocumented in the driver |
| 6 | CSR_RESET reset value | 0x10 (bit 4) | 0 | open |
| 7 | CSR_GIO_CHICKEN_BITS reset value | 0x07800200 | 0 | open |
| 8 | CSR_DBG_HPET_MEM_REG reset value | 0xffff0500 | 0 | open |
| 9 | CSR_GIO_REG | 0x001f0046 (link/L0s state) | 0 | open: should follow the PCIe link state |
| 10 | CSR_MAC_SHADOW_REG_CTRL reset value | 0x802fffff | 0 | open |
| 11 | CSR_MAC_ADDR*_STRAP | 0xd55555d5 (unprogrammed) | 0 | open (both are rejected by the driver, so it falls back to OTP either way) |
| 12 | ALIVE latency | 45.6 ms (cc-a0, no IML) | IML 2 ms + ALIVE 15 ms | **changed (derived)**: IML 25 ms (the driver's AX210 comment says 20-30 ms) + 20 ms, so ALIVE comes ~45 ms after CPU_INIT_RUN (see models/wifi/DERIVED.md) |
| 13 | IML spin | n/a (no IML) | the driver's time-bounded spin on HW_INT_CAUSES + LTR_LAST_MSG | driver behaviour: the read count scales with IML time and guest speed; LTR_LAST_MSG before IML is unsampled |

Rows 4-11 are reset values. They do not change the driver's decisions today:
the driver only reads, modifies and writes these registers back. They stay
open until an AX211 (so-a0) trace exists, because copying 22000-family values
onto a CNVi part would be a guess.

## Template notes for the next device (an Intel GPU)

* **Passthrough of the GPU.** An Intel iGPU is at 00:02.0. It needs:
  * its own IOMMU group (usually the case),
  * the host console and display driver moved away from it (boot the trace host headless or on another GPU),
  * QEMU's IGD options for a legacy VGA/OpRegion boot,
  * or, simpler, a discrete Arc card.
  
  The vfio_trace.sh flow (override → vfio-pci → restore) is unchanged.
* **Volume.**
  * `x-no-mmap` traps every BAR access. That is fine for MMIO registers, but the GTT/LMEM BAR and the framebuffer aperture would be trapped as well. Expect 10^6-10^7 accesses per modeset, and a slow guest.
  * Keep sequences short: probe, one modeset, one batch, unload.
  * Filter later with `seq --phase`.
  * A per-BAR filter (trace only BAR0) can be done in post-processing (`space == bar0`).
* **Interrupts.** i915/xe use MSI. Keep `x-no-kvm-msi=on` so each interrupt is traced.
* **DMA.** Not visible: GuC/HuC firmware and ring contents go by DMA. The trace shows only the MMIO that triggers them. For command streams, add a guest-side dump: debugfs or a GuC log.
* **Display.** Pair the trace with the panel or monitor state: EDID, link-training results in dmesg (`drm.debug=0x1e` adds the driver's view to the MSG lines).
* **Safety checklist** (as used on the trace host):
  * one VM, at most 4 GB;
  * only the named BDF;
  * no persistent config;
  * snapshot `lspci -nnk`, `lsmod`, `ip -br link` before the run, and diff after;
  * remove the work dir;
  * report the restore.
