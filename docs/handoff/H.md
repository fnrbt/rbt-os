# Track H: hypervisor (VMM in the fsc OS), handoff

## Owned
- `os/vmx.fs`: SVM and VMX behind one interface, NPT/EPT, vCPU load/run, XSAVE/XCR0 switch, stubs.
  - It is GENERATED from `H/src/vmx_head.fs` + `src/stubs.fs` + `src/vmx_body.fs` by `src/mkvmx.sh`.
    Edit vmx_body.fs.
- `os/hv_dev.fs`: platform devices (x2APIC LAPIC, IOAPIC, PIT, 16550, CMOS, PIC stubs), the instruction decoder,
  GPA→host, and the HVM_* vCPU↔VMM message codes.
- `os/hv_virtio.fs`: virtio-mmio transport, plus backend procs: console, blk (RAM disk), net (local ARP/ICMP responder),
  and input/gpu config space.
- `os/hv_vmm.fs`: VMM proc per guest, vCPU procs, Linux boot-protocol loader, fw_cfg options, reboot/teardown.
- `os/hv_acpi.fs`, `os/hv_gpu.fs`, `os/hv_input.fs`, `os/hv_vnetnd.fs`: new, unsubmitted (see below).
- `os/HYPERVISOR.md`: design, proc layout, message kinds, verdict matrix, gaps, live-driver-oracle section.
- `harness/hv/`:
  - `hv_run.sh`, `hv_claim.sh`, `mkinitrd.sh`, `hvtest_virtio.sh` (in set 1);
  - `mkdistro.sh`, `hv_desktop.sh` (unsubmitted);
  - `scripts/hv_stubs.{S,sh}`.

## Landed
- Nothing yet. The pre-wave vmx.fs/hvInit code in the tree is the old version.

## Pending
- **H/1215-022617-1571547**, --after L.
  - Description includes "REMOVES base:hvInit call in kernel.fs"; R confirmed it passes the deletion guard.
  - Content: VMM proc per guest, SVM (VMX symmetric, untested), devices, virtio-mmio console/blk/net, Linux boot.
  - Claims (selftest-H-1215-020705, 3/3 PASS on the mdai pool, nested SVM):
    - `harness/hv/hv_claim.sh test`
    - `harness/hv/hv_claim.sh linux`
    - `GUEST_SMP=2 NOREBOOT=1 harness/hv/hv_claim.sh linux`
  - Known latent issue: all 3 backends write ONE vmm ring, which violates SPSC. Harmless with -smp 1.
    Set 2 fixes it with per-backend up rings.

## Unsubmitted (handoff/H/overlay, handoff/H/overlay_set2; see overlay/NOTES.txt)
1. **Set 2** (`overlay_set2`).
   - Content:
     - one proc per vCPU, with HVM_* messages over down/up rings;
     - one up ring per backend;
     - VM teardown that frees RAM, NPT, rings and vCPU pages, then prints
       "[HV] teardown: free pages before=A after=B OK|LEAK";
     - reboot loop (opt/fsc/hv/boots);
     - soak mode (cmdline hvsoak=S, hvreboot=N; hv_run.sh SOAK_BOOTS/SOAK_SECS).
   - State: one compile error fixed (duplicate vmServe), not rebuilt since, never booted.
2. **Set 3 WIP** (`overlay`). Set 2 plus:
   - chunked guest RAM: a 2 MiB chunk map; RAM above 3G goes to 4G+ with an e820 entry; opt/fsc/hv/mem=MiB.
     Backends now use bqRangeOk/bqCopyIn/bqCopyOut, and bqHost only within one chunk.
   - virtio-gpu 2D backend proc plus a stub compositor that blits to GOP. Uses J's compositor protocol v1
     (comp_proto.fs), enabled by fw_cfg opt/fsc/hv/gpu=WxH.
   - virtio-input keyboard and tablet procs.
   - ACPI tables (RSDP/XSDT/FADT/MADT/DSDT with \_S5) and PM1 fixed hardware with a power button.
     Enabled by opt/fsc/hv/acpi=1.
   - vmnet backend on N2's netdev (hv_vnetnd.fs, not wired in yet).
   - State: typecheck errors fixed, rebuild not finished, never booted.

## Open bugs and risks
- **VMX is completely untested.** No Intel host is available; the dev VM and the pool host are both AMD.
- **Console is slow when nested:** 20–40 ms per guest line.
  - Set 2 makes every UART register access a vCPU→VMM round trip.
  - Measure first. If it's too slow, handle LSR/IER reads locally in the vCPU proc with a cached copy.
- **Duplicate definitions:** fsc AutoOpen collisions shadow names silently. Prefix device functions with v.
  The vmServe duplicate came from a splice.
- **Hex literals ≥ 0x80000000 sign-extend.** Use hvM32 or shifts.
- **fsc operator precedence:** `a <= b >>> 21` parses wrong (`>>>` is in the comparison class). Always parenthesise.

## Next steps, in order
1. Build `overlay_set2`:
   `OV=handoff/H/overlay_set2 src/build.sh`, after re-applying the kernel.fs/files.txt deltas onto the current tree.
   Fix compile errors.
2. Run the 3 set-1 claims on the pool. Then run the soak:
   `SOAK_BOOTS=21 SOAK_SECS=600 TIMEOUT=2400 harness/hv/hv_claim.sh linux`.
   Check for OK (not LEAK) and equal free pages at boot 2 vs the last boot.
3. Fill SET2_RESULT and SOAK_RESULT in HYPERVISOR.md. Then `w selftest` and `w submit --after H/1215-022617-1571547`.
4. Build `overlay`, then test the claims again, and add a 2 GiB and a 4 GiB RAM run (opt/fsc/hv/mem).
5. GPU/input: test with the stub compositor (`-vga std`, screendump). Chain --after J set B (comp_proto) and
   M3 (bufOrders 13, 16 MiB bufs). Convert to M's buf capabilities (bufGive/ringSendBuf...).
6. Netdev: add hv_vnetnd.fs to files.txt and spawn hvNetNdProc instead of hvNetProc. Chain --after N2 set 5
   (unregister). Drop the local responder and the fw_cfg flag.
7. Disk: blk backend over V's bdev. Use the GPT partition "FSCVM-*" via partFindName + bdevOpen in the backend proc.
   Emulate FUA as write+flush. Use one handle per worker.
   - Depends on V3/1215-020347-1389550 (pending). It restores the storage build entries and the storageInit line;
     on baseline bb5b6789 storage is not compiled at all.
   - Also depends on V5 (FSCVM-* writable, partFindName, ready flag). V5 is NOT submitted: it is in
     handoff/V/v5-overlay/. Chain --after V5 once it has a set id.
8. Distro: run `harness/hv/mkdistro.sh` (untested; simplify the hv-agent hash line). Then run `hv_desktop.sh`.
   Implement the opt/fsc/hv/disk and opt/fsc/hv/keys fw_cfg on the OS side. Add a GNOME row later.

## External inputs
- **Linux guest kernel (claims):** Ubuntu host kernel `vmlinuz-7.0.0-48-generic`.
  - It is cached by the harness at `fakegpu/runs/.kernel/`. It is a copy of `/boot/vmlinuz-7.0.0-48-generic`,
    which is root-only on the dev VM.
  - sha256: f913bd9c704ac8a5fc7f06603d8edc5f93714e9ebadade2a846c4cb0beb410a3.
  - Any x86-64 bzImage with virtio_mmio, virtio_console, virtio_blk and virtio_net works.
    Override it with KERNEL=.
- **initrd:** built on every run by `harness/hv/mkinitrd.sh` from a static busybox.
  - Source is Ubuntu package busybox-static 1:1.37.0-7ubuntu1 (`/usr/bin/busybox`).
  - The /init script is in mkinitrd.sh.
- **Distro image (mkdistro.sh, not yet run):** Debian 12 nocloud qcow2, build 20261209-2687.
  - Pinned SHA512 644f6a0920e65145731615b3de5da3de0fa4e56ea50bbda9700abda6c68fbfcf0c387c2f9cfe478e6f396cbaa41088c56058cf0078cd2a480a856149b1f12106.
  - Packages come from snapshot.debian.org 20261209T000000Z: sway, foot, grim, mesa.
  - Output goes to the script's OUT dir, never git.
- **Pool host:** nested SVM, used only through `B_REMOTE=<pool> tools/build/b run` (hv_claim.sh does this).
  Nothing of track H remains on it (checked at wind-down).
- **Agreements with other tracks:**
  - J: compositor protocol v1. Spec at scratchpad/trackJ/COMP_CLIENT_API.txt.
  - M: 16 MiB bufs in M3; buf capabilities.
  - N2: set 5 unregister API, vmnet slot reuse.
  - V: FSCVM- partition, partFindName in V5, NVMe 512 B LBA.
