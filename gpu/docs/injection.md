# Injecting compiled ISA into Linux drivers (and other oracles)

Once we can emit AMD GCN3 or Intel Gen12 bytecode, the open question is how
to *check* it. There is no single oracle, so this doc enumerates every
practical option, ranks them by effort, and picks the path we actually set
up first.

For context: `../fsc` and `../fsc-amd` already have one half of this story —
a vfio-user fake PCI display device backed by a Python "GPU model" that
makes Linux's `i915` and `amdgpu` bind cleanly. Those backends complete PM4
and SDMA packets *without executing the shader bytecode the packets point
to*. The relevant gap for this project: a backend that **executes** shader
bytecode against our emulator and routes the results back to the guest.

That gap is also exactly what is needed to move from "Linux's driver
attaches" to "Linux runs a shader and gets the right answer."

## Tiered options

### Tier 1 — host-side, no QEMU, encoder/decoder only

The fastest signal. Uses tools we already have installed on the host.

| Tool                                  | What it gives us                              |
| ------------------------------------- | --------------------------------------------- |
| `llvm-mc -triple amdgcn -mcpu=gfx803` | Round-trip Polaris assembly ↔ bytes oracle.   |
| `llvm-objdump -d --mcpu=gfx803`       | Canonical Polaris disasm.                     |
| `llc -mtriple=amdgcn-amd-amdhsa`      | LLVM IR → Polaris asm (we use this already).  |
| `clang -target amdgcn` + OpenCL hdrs  | C/OpenCL → bytes, when libclc is installed.   |

For Intel Gen12 the analogous local tools (`ocloc` from
`intel-compute-runtime`, IGC) are *not* installed on this host. They are
apt-installable but we have no reason to do it yet — first slice is AMD.

CLRX (CLRadeonExtender) is a third-party Polaris-aware
assembler/disassembler. Not packaged on this distro and llvm-mc already
covers the same need. Worth keeping in mind as a second oracle but not
worth installing yet.

**What we get here:** Encoder + decoder correctness, byte-for-byte.
**What we don't get:** Anything about how Linux drivers feed our bytes to
hardware, or any execution check beyond our own emulator.

### Tier 2 — host-side, no QEMU, execution semantics

| Tool                  | What it gives us                                       |
| --------------------- | ------------------------------------------------------ |
| Our IR interpreter    | Reference semantics; backend results must match.       |
| gem5 (VEGA model)     | Independent ISA simulator. Note: gem5 *removed* the    |
|                       | GCN3 model in favour of VEGA; semantics overlap but    |
|                       | are not identical. Useful for instructions that exist  |
|                       | in both, mostly compute primitives.                    |
| Multi2Sim (GCN sim)   | Unmaintained but historically targeted gfx7/8 directly.|

**What we get here:** A second emulator we can diff against, instruction by
instruction, for the common subset.

### Tier 3 — QEMU + Linux guest, fake GPU, *we* execute the shader

This is the interesting target. Pattern:

```
+--------------------- QEMU guest ------------------------+
|  Linux 6.17 kernel                                       |
|  amdgpu (or i915) bound to vfio-user-pci device          |
|  userspace: ROCm / OpenCL / Mesa / raw libdrm_amdgpu     |
|                                                           |
|  user submits compute kernel containing our bytecode      |
|                                                           |
|  ┌─ vfio-user socket ─┐                                  |
+--│-------------------│-------------------------------+
   ▼                   │
+----------------- host backend (our code) ------------+
| - PCI config, BAR0 register reads/writes             |
| - PM4 ring & doorbell handling                       |
| - On DISPATCH_DIRECT/INDIRECT_BUFFER, *read shader   |
|   bytes from guest RAM*, hand them to our emulator   |
| - Run emulator on a flat memory view of guest RAM    |
| - Write results back where the kernel expects them   |
| - Fire IH/MSI to unblock guest                       |
+------------------------------------------------------+
```

The shape of this backend is closely parallel to
`../fsc-amd/scripts/fake_gpu_vfio_user.py` — both are vfio-user fake-AMD
PCI devices that satisfy Linux's `amdgpu`. The differences:

- That backend exists to drive the *fsc* OS's driver-probe loop. It accepts
  PM4 packets and pretends success.
- The backend we want here is in *this* repo, written from scratch (we
  don't touch fsc-amd), and intercepts the shader pointer the PM4 stream
  carries — then *runs the shader* in `Gpu.AmdEmu`.

This is the strongest oracle short of real hardware: the actual Linux
driver, actual Mesa/ROCm userspace, doing actual command submission, with
our project supplying the GPU's compute side.

#### Submission paths from the guest

Several layers can drive a compute job inside the guest. Listed shallowest
first:

1. **Raw `libdrm_amdgpu` ioctls.** A small C program builds an
   `amdgpu_bo` containing the shader, an `amdgpu_bo` containing input
   buffers, builds a PM4 IB with `PACKET3_SET_SH_REG` + `DISPATCH_DIRECT`,
   submits via `AMDGPU_CS` ioctl. Smallest surface area, easiest for us to
   reason about, but writes raw PM4 ourselves.
2. **OpenCL via Mesa Clover / rusticl.** Mesa's OpenCL implementation
   compiles the kernel through llvm + lowers to GCN through Mesa's `r600g`
   or `radeonsi` Gallium backend. Userspace is bigger; harder to control
   what bytes show up in the IB.
3. **ROCm / HSA Code Object v5.** ROCm requires the kfd interface and a
   supported GPU. `kfd` is the right interface for compute, but supporting
   it on a fake backend is more work.

Path 1 is the right first target. Mesa/ROCm are nice-to-have later.

#### Where the boundary is between Linux drivers and our code

The amdgpu kernel module sees a PCI device with vendor/device matching
Polaris10 (1002:67df). It does GMC/GART setup, ring init, etc. — all of
this is what fsc-amd already proves out for the driver-probe loop. The new
work is in the *backend's PM4 handler*:

- `PACKET3_INDIRECT_BUFFER` → fetch the IB bytes from guest RAM at the
  given GPU VA, walk them.
- Within the IB, `SET_SH_REG` writes set up COMPUTE_PGM_LO/HI (the shader
  VA) and COMPUTE_PGM_RSRC1/RSRC2 (resource descriptors), plus kernarg
  pointers in USER_DATA registers.
- `PACKET3_DISPATCH_DIRECT` says "launch one or more workgroups of size N
  using the most recently programmed shader". The backend now has
  everything: shader VA, workgroup size, kernarg pointer.
- Backend reads the shader bytes from the guest's RAM view, hands them and
  the kernarg memory to our emulator, runs to s_endpgm, propagates any
  writes back.
- Backend signals completion via a fence (EVENT_WRITE_EOP) writing to the
  fence address in guest RAM, then raises the MSI vector amdgpu is
  expecting.

### Tier 4 — real hardware passthrough

Possible only on hosts with a spare AMD discrete GPU. Not on this host
(only a virtio-gpu is present; this machine itself is a guest). Documented
for completeness — when someone has a Polaris-class card we can:

```sh
modprobe vfio-pci ids=1002:67df
qemu-system-x86_64 -enable-kvm \
  -device vfio-pci,host=0000:XX:YY.Z \
  ...
```

and submit the same compute kernels through the real `amdgpu` against the
real silicon. Diff against our emulator; any divergence is a bug in *us*.

## What we set up in this project, in order

1. **`tools/llvm_roundtrip.sh`** — Tier 1, *done*.
   - Input: a `.ll` or `.s` source.
   - Steps: `llc` → `.s`, `llvm-mc` → `.o`, `llvm-objcopy` → `.bin`,
     `llvm-objdump` → disasm.
   - Compares against our `gpu disasm` of the same `.bin`.
   - Pass criterion: line-for-line match (modulo whitespace).
2. **`tools/qemu/run.sh`** — Tier 3 chassis (no GPU), *done*.
   - Boots Linux in TCG with a busybox initramfs, runs a /init that prints
     a serial-port proof line and powers off. Used as the integration
     harness for everything below.
3. **`tools/qemu/fake_gpu/server.py`** — Tier 3 vfio-user backend skeleton,
   *done at protocol level*.
   - Independent Python vfio-user server. Implements VERSION (with the
     QEMU-10.1 NUL-terminated JSON capabilities quirk), DMA_MAP/UNMAP,
     DEVICE_GET_INFO, GET_REGION_INFO (config + BAR0 + BAR2 + BAR5),
     REGION_READ/WRITE, GET_IRQ_INFO, SET_IRQS, RESET. PCI config is
     shaped as Polaris10 (1002:67df) so Linux enumerates it correctly.
   - Shares no code with `../fsc-amd/scripts/fake_gpu_vfio_user.py` — that
     backend exists for the fsc OS's own driver. Ours owns the
     shader-through-emulator path (still to come).
4. **`tools/qemu/run_with_gpu.sh`** — Tier 3 wiring, *done*.
   - Starts the backend, waits for the socket, boots QEMU with
     `-device vfio-user-pci,socket=...` pointing at it. Guest /init walks
     `/sys/bus/pci/devices/` and emits `GPU-FAKEGPU-VISIBLE: ok` when our
     1002:67df appears. Current state: clean handshake, no backend
     errors, guest sees the device.
5. **`tools/submit/`** — Tier 3 guest userspace (future).
   - `amdgpu_submit_compute.c`: minimal libdrm_amdgpu program that builds
     a PM4 IB referencing a shader binary, submits, reads back result.
   - Lives in the initramfs.
6. **MMIO/PM4/IH register shimming** (future).
   - Grow `tools/qemu/fake_gpu/server.py` to satisfy what `amdgpu` actually
     pokes at on Polaris — kernel-driver-level register file, ATOM ROM
     stub, GMC/GART defaults, etc. fsc-amd's backend has tracked the same
     journey already; we can refer to its log of register addresses but
     we won't copy its code.

Steps 1–4 are the deliverables of this round. Step 5 (guest userspace
program that triggers a compute dispatch) and step 6 (enough MMIO for
amdgpu to bind, not just enumerate) are the next round.

## What this *does not* mean

- This is not a replacement for the fsc-amd backend. fsc-amd's backend
  exists to drive the fsc OS's own driver against fake hardware. Our
  backend exists to drive Linux's amdgpu against fake hardware whose
  compute side we control. Both are useful and they don't collide.
- This is not a real GPU driver. We are not building i915 or amdgpu —
  Linux already has those. We are building the *device side* they talk to.
- This is not gem5. gem5 is a CPU+GPU simulator that runs binaries under a
  fixed model. Our emulator is plugged into Linux's actual driver
  semantics, including queue submission and IRQs.
