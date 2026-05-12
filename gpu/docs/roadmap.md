# Roadmap

Ordered by leverage. Each milestone is a self-contained deliverable with a
concrete pass criterion.

## M1 — End-to-end Linux → backend → emulator (toy MMIO protocol)

**Why first:** this project's reason to exist is "compile our ISA, run it
through Linux drivers". Until *any* shader actually executes via a real
Linux userspace path, the value proposition is unproven. Doing this with a
small custom MMIO ABI (rather than satisfying `amdgpu`) keeps it small —
the amdgpu-binding journey can come later, on top of the same chassis.

**Deliverables:**
- `gpu exec amdgcn3 ...` F# CLI: takes shader bytes + a memory image +
  kernarg offset, runs the emulator, writes the image back.
- BAR0 reg layout `FSCP` (fake-shader compute protocol) in
  `tools/qemu/fake_gpu/server.py`: control regs + a scratch arena.
  On `DISPATCH` write, the backend shells out to `gpu exec`.
- A small C program in the guest that mmaps `/sys/.../resource0`,
  installs a shader + kernargs + input buffers, fires DISPATCH, polls
  STATUS, reads the output buffer back, and emits a proof line.
- `tools/qemu/run_with_gpu.sh` extended to build the C program and
  include it in the initramfs.

**Pass criterion:** the guest C program runs the vadd kernel through our
backend and validates `c[i] == a[i] + b[i]` for 64 lanes. `GPU-EXEC: ok`
on the serial port.

## M2 — Branches + EXEC mask divergence

**Why next:** without per-lane conditional execution, the emulator can
only run straight-line kernels. Any "real" compute kernel past vadd needs
control flow.

**Deliverables:**
- IR: `If` already exists; add a working interpreter case + a lowering
  pattern for the AMD backend.
- GCN3: add `v_cmp_*` (VOPC), `s_and_saveexec_b64`, `s_andn2_b64`,
  `s_or_b64`, `s_cbranch_execz`, `s_cbranch_execnz` to the
  decoder/encoder/emulator. EXEC mask save/restore stack in `AmdEmu`.
- A new LLVM fixture (`abs.ll`: `c[i] = |a[i]|`) round-trips through the
  oracle.
- Quotation frontend: `if/then/else` lowering.

**Pass criterion:** the `abs` kernel written as an F# quotation lowers,
runs in our emulator, and produces correct outputs for inputs spanning
positive/negative values.

## M3 — Float arithmetic

**Why next:** unlocks the entire numeric kernel space (saxpy, matmul,
reductions). Cheap (one new ScalarTy + a handful of new opcodes).

**Deliverables:**
- IR: `Bin` over `Scalar F32`.
- GCN3: `v_add_f32`, `v_mul_f32`, `v_mac_f32`, `v_fma_f32` (VOP3),
  `v_mov_b32` of float, inline-float source encodings (already in
  decoder, extend emulator to honour them).
- Tests: f32 saxpy via the quotation frontend, byte-checked against LLVM.

**Pass criterion:** quotation `<@ fun (a, x, y) -> y.[i] <- a * x.[i] + y.[i] @>`
with f32 buffers compiles to bytes that match LLVM's saxpy for f32 inputs
within ULP error of a CPU reference.

## M4 — Reductions and LDS

**Why:** the next class of useful kernels (sum, dot product, prefix scan)
all use shared memory. Stretches the emulator's memory model beyond flat.

**Deliverables:**
- IR: `LoadShared`, `StoreShared`, barriers.
- GCN3: `ds_read_b32`, `ds_write_b32`, `s_barrier`, `s_waitcnt
  lgkmcnt(0)`.
- AmdEmu: per-workgroup LDS buffer, barrier synchronisation across
  wavefronts.
- Test: 64-element sum reduction.

## M5 — Real `amdgpu` binds to our backend

**Why:** the strongest possible Linux oracle. Reuses the protocol skeleton
from M1 but grows the backend's register file to satisfy what the kernel
actually pokes. This is the journey ../fsc-amd has already taken for its
own driver; we follow a similar shape but for compute, not display.

**Deliverables:**
- ATOM ROM stub
- GMC/GART defaults; BAR5 doorbell handling
- MSI capability in PCI config; IRQ injection
- PM4 ring: parse `SET_SH_REG` + `DISPATCH_DIRECT`; route the indicated
  shader through our emulator.

**Pass criterion:** Linux logs `amdgpu 0000:00:02.0: ... amdgpu kernel
modesetting enabled` (or its compute equivalent) and a guest program using
libdrm_amdgpu's compute submission gets a correct answer back.

## M8 — Unified target abstraction + SPIR-V backend

**Why:** the same F# quotation should run on whatever GPU shows up under
QEMU or on bare metal. virtio-gpu (the only paravirtualised GPU that
executes real shaders) speaks SPIR-V through virgl; AMD Polaris and
Intel Xe-LP speak their own ISAs. With a `GpuTarget.compile` entry point
plus a SPIR-V backend, fsc's driver layer can plug into a single F#
interface and dispatch to whichever backend matches the visible PCI
device.

**Deliverables:** *done.*

- `src/SpirV.fs`: emit valid Vulkan 1.0 SPIR-V for the pointwise
  pattern; validated via `spirv-val`. ~340 LOC.
- `src/GpuTarget.fs`: `Target.AmdGcn3 | IntelGen12 | SpirV`,
  `compile`/`compileQuotation`, `detectTarget` that reads
  `/sys/bus/pci/devices/*/vendor` to pick a default.
- Tests: same vadd quotation compiles to byte-identical-to-LLVM
  Polaris bytes *and* to spirv-val-accepted SPIR-V.

**Open:**

- SPIR-V coverage of the if/else and reduce kernels we already handle on
  the AMD side.
- An actual virgl submission path in fsc (Vulkan compute pipeline,
  descriptor set, dispatch). Probably lives in fsc proper.

## M6 — Intel Gen12 / Xe-LP

**Why later:** less leverage than the AMD work because we have no clean
local execution oracle, and most of the foundational pieces (IR, frontend,
optimizer, vfio-user chassis) already work. The Intel work is naturally
parallelisable to AMD on most layers.

**Deliverables:**
- Gen12 decoder/encoder per `docs/intel_isa.md`.
- Gen12 EU thread emulator: SIMD16 default, region descriptors.
- IR → Gen12 lowering for the pointwise pattern.

**Pass criterion:** the same F# quotation that produces `vadd_gfx803.bin`
also produces Gen12 native bytes that our Gen12 emulator runs to the
correct result.

## M7 — Polish & quality of life

- Better IR validator (full type-checking).
- More test fixtures (matmul, prefix scan, transpose).
- Quotation frontend error messages with source line info.
- `gpu disasm` works for both amdgcn3 and gen12.
- **VOP3 form of VOP2 ops + output modifiers.** LLVM's clamp lowering
  (`y = max(x, x)` with the clamp bit set) generates VOP3 op 0x10B
  = `VOP3_BASE + VOP2_op`. We currently decode only VOP3a `v_mul_lo_u32`
  (op 0x285); the VOP2-as-VOP3 family (0x100..0x13F) and the clamp/omod
  modifiers need decoder/encoder/emulator support before a clamp-style
  kernel can round-trip.
- **IR If lowering to GCN3.** The pattern matcher in AmdBackend only
  handles pointwise; for an if/else quotation we currently can validate
  + interpret the IR but not lower to bytes. A real codegen with
  register allocation is the right tool here.

## Order of execution this session

1. **M1** (highest leverage; unique value prop).
2. **M3** (cheap; unblocks numeric kernels).
3. **M2** (architecturally significant; sets up M4 and M5).
4. As much of **M4/M5/M6** as fits.
