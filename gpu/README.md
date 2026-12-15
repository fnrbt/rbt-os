# gpu

A dotnet F# project that compiles compute kernels — written either as F#
quotations or as hand-built IR — into AMD Polaris (GCN3 / `gfx803`) machine
code, and runs them in a software wavefront emulator. Cross-checks against
LLVM 20 byte-for-byte. A Linux process running in QEMU drives the
emulator end-to-end through a fake vfio-user PCI device.

Built as the next phase of work after the fake-GPU and real-driver
experiments in `../fsc` (Intel) and `../fsc-amd` (AMD). Where those
projects make Linux's `i915` and `amdgpu` bind to an emulated PCI device,
this project goes up the stack: shaders compiled to real hardware ISA,
executed in a software model precise enough to validate against the
canonical LLVM compiler.

## What works today

### F# quotation → real Polaris bytes

```fsharp
let q =
    <@ fun (a: Quotation.Buf<int32>)
           (b: Quotation.Buf<int32>)
           (c: Quotation.Buf<int32>) ->
          let i = Quotation.workitemX ()
          c.[i] <- a.[i] + b.[i] @>

let k     = Quotation.Compile.kernel "vadd" (64,1,1) q.Raw
let bytes = AmdBackend.lowerKernelBytes k
```

The bytes produced are **byte-identical** to `llc -mtriple=amdgcn-amd-amdhsa
-mcpu=gfx803 -O2 vadd.ll` for the equivalent LLVM IR — for vadd-shape
kernels in i32, u32, and f32. The integer multiply variant uses VOP3a
`v_mul_lo_u32` and is also bit-perfect.

### The full pipeline

```
F# quotation
    │  Quotation.Compile.kernel
    ▼
Gpu.Ir.Kernel  ──►  Ir.Print.kernel   (debug)
    │              Ir.Validate.kernel (use-before-def, binding checks)
    │              Ir.Interp.runCompute (scalar reference interpreter)
    │  Ir.Optimize.cse
    ▼
Gpu.Ir.Kernel (CSE'd)
    │  AmdBackend.lowerKernel  (pattern matchers)
    ▼
AmdGcn3.Instr list
    │  AmdGcn3.encode
    ▼
uint32 []  ──────►  AmdGcn3.disassemble  (mnemonics matching llvm-objdump)
    │  AmdGcn3.decode      (round-trips bit-perfect)
    │
    ▼
AmdEmu.run (wavefront-level: 64 lanes, EXEC mask, VCC, SCC, flat memory, 64K LDS)
```

The same `AmdEmu.run` accepts bytes from *any* source — our own emitter,
or `llc -mcpu=gfx803`, or `llvm-mc`. The test suite drives all three.

### Linux drives the emulator (FSCP path)

A Linux process inside QEMU `mmap`s the BAR0 of a fake-Polaris PCI device
(vendor `0x1002`, device `0x67df`), writes shader bytes + kernargs + I/O
arrays to BAR0, fires the `DISPATCH` doorbell, polls `STATUS`, and reads
results back. The host backend (in `tools/qemu/fake_gpu/server.py`) speaks
the `vfio-user` protocol to QEMU, intercepts the doorbell write, shells
out to `dotnet src/bin/Debug/net10.0/Gpu.dll exec amdgcn3 ...`, and writes
the mutated memory image back to BAR0.

Three guest demos pass end-to-end:

| Kernel       | Shape                                         | Emu steps |
| ------------ | --------------------------------------------- | --------- |
| `fscp_vadd`  | `c[i] = a[i] + b[i]`, 64 lanes                | 19        |
| `fscp_branchy` | divergent if/else with separate stores      | 26        |
| `fscp_sum`   | LDS staging + lane-0 uniform-loop reduction   | 469       |

### Test corpus

`tools/check_all.sh` runs every check in order. Currently green:

- 24 in-process F# tests (`dotnet run --project src -- test`)
- 9 LLVM kernel round-trips (`tools/llvm_roundtrip.sh`): vadd, saxpy,
  vadd_f32, saxpy_f32, abs_i32, branchy, lds_demo, sum_reduce, fmax_f32
- 3 end-to-end demos via QEMU (`tools/qemu/run_with_gpu.sh`)

## Layout

```
docs/
  amd_isa.md         GCN3 encoding tables (SOPP/SOP1/SOP2/SOPK/SMEM/
                     VOP1/VOP2/VOP3a/VOPC/DS/FLAT) and gotchas.
  intel_isa.md       Gen12 / Xe-LP notes; Mesa oracle, decoder/emulator/backend status.
  pipeline.md        Compilation pipeline design.
  injection.md       Tiered design space for "test against Linux drivers".
  plan.md            Phased plan and current-status table.
  roadmap.md         Milestones M1..M7 with concrete pass criteria.
src/
  Ir.fs              Typed SSA IR + pretty-printer + validator + interpreter + CSE
                     (incl. shared memory, barriers, atomics, typed images).
  IrKernels.fs       Hand-built IR kernels (pointwise binary i32/f32).
  Quotation.fs       F# quotation frontend (Buf<'T>, workitemX/Y/Z, builtins, ops).
  AmdGcn3.fs         GCN3 decode + encode + disassemble.
  AmdEmu.fs          GCN3 wavefront emulator (wave64, EXEC/VCC/SCC, LDS, flat mem).
  AmdBackend.fs      IR → GCN3 lowering (currently pointwise pattern only).
  IntelGen12.fs      Superseded stub (see Intel/ and IntelBackend.fs).
  IntelEmu.fs        Superseded stub (see Intel/Gen12Emu.fs).
  Intel/             Gpu.Intel library (NativeAOT-safe): Gen12 decoder,
                     printer (byte-identical to Mesa gentool), encoder,
                     SWSB scheduler, EU emulator (strict SWSB hazard
                     checking), thread payload builder.
  IntelBackend.fs    IR → Gen12 SIMD8/16/32 compute kernels (Mesa brw thread ABI, RA + spills).
  IntelTests.fs      Mesa corpus tests: disasm vs gentool, re-encode, emulator.
  IntelBackendTests.fs  Backend kernels on the emulator vs CPU references.
  Tests.fs           In-process test driver.
  Program.fs         CLI: test, disasm, exec.
tests/
  *.ll               LLVM IR fixtures used by tools/llvm_roundtrip.sh.
  *_gfx803.{s,o,bin,dis}
                     Generated artefacts (LLVM assembly, ELF, .text bytes,
                     reference disassembly). Committed as oracles.
tools/
  llvm_roundtrip.sh  Compile .ll → .o → bytes; diff our decoder vs llvm-objdump.
  check_all.sh       Build + tests + every LLVM round-trip.
  qemu/setup.sh      One-time: copy the host kernel into ~/.cache/gpu-qemu/.
  qemu/build_initramfs.sh
                     Tiny busybox initramfs builder.
  qemu/run.sh        Boot Linux in QEMU (no GPU).
  qemu/run_with_gpu.sh
                     Boot Linux with the fake vfio-user GPU + run guest demos.
  qemu/fake_gpu/server.py
                     vfio-user backend (Polaris PCI device + FSCP protocol).
  qemu/guest/fscp_*.c
                     Static guest binaries that drive a dispatch.
```

## Build and run

```sh
# Build + every test we can run on the host.
tools/check_all.sh

# CLI demo: disassemble a .text byte stream.
dotnet run --project src/Gpu.fsproj -- disasm amdgcn3 tests/vadd_gfx803.bin

# CLI demo: execute a shader against an in-memory image.
dotnet run --project src/Gpu.fsproj -- exec amdgcn3 \
    --shader tests/vadd_gfx803.bin \
    --memory /tmp/mem.bin \
    --kernarg-offset 0x4000

# QEMU + Linux + fake-GPU + emulator end-to-end.
tools/qemu/setup.sh         # one-time: cache /boot/vmlinuz-* readably
tools/qemu/run_with_gpu.sh  # ~10s; expects FSCP-{VADD,BRANCHY,SUM}: ok
```

## ISA coverage (GCN3 / gfx803)

Decoder, encoder, and emulator all implement the same subset:

| Format | Opcodes                                                                |
| ------ | ---------------------------------------------------------------------- |
| SOPP   | `s_nop` skip, `s_endpgm`, `s_branch`, `s_cbranch_{scc0,scc1,execz,execnz}`, `s_barrier`, `s_waitcnt` |
| SOPK   | `s_movk_i32`, `s_cmpk_lg_i32`                                          |
| SOP1   | `s_mov_b32`, `s_{and,or,andn2}_saveexec_b64`                           |
| SOP2   | `s_add_i32`, `s_{and,or,xor}_b64`                                      |
| SMEM   | `s_load_dword{1,2,4,8,16}`                                             |
| VOP1   | `v_mov_b32`                                                            |
| VOP2   | `v_{add,mul,min,max}_f32`, `v_{lshlrev,add_u32,addc_u32,sub_u32,max_i32}` |
| VOP3a  | `v_mul_lo_u32`                                                         |
| VOPC   | `v_cmp_{lt,eq,gt}_i32`, `v_cmp_eq_u32`                                 |
| DS     | `ds_write_b32`, `ds_read_b32`                                          |
| FLAT   | `flat_load_dword`, `flat_store_dword`                                  |

That's ~36 distinct opcodes — enough to run every LLVM kernel in
`tests/*.ll`, including LDS staging, a SCC-driven uniform loop, and an
EXEC-divergent if/else. New opcodes get added in response to each new
test fixture.

## Milestone status

See `docs/plan.md` and `docs/roadmap.md` for the live tracker. Done:

- **M1** — end-to-end Linux → fake-GPU → emulator via FSCP.
- **M2** — branches/EXEC + IR if/else + quotation if/then/else.
- **M3** — f32 arithmetic (quotation → byte-identical-to-LLVM).
- **M4** — LDS + s_barrier + uniform-loop sum-reduction.

Open:

- **M5** — real `amdgpu` binds to our backend. Requires growing the
  vfio-user server's MMIO surface (MSI cap, ATOM ROM, GMC/GART, PM4 ring
  parser). `../fsc-amd`'s backend has tracked this journey; we follow a
  similar shape but for compute.
- **M6** — Intel Gen12 / Xe-LP. Decoder, encoder, EU emulator and IR
  backend are in place (oracle: Mesa built from source, see
  docs/intel_isa.md). Open: end-to-end through the fake GPU's
  GPGPU_WALKER under Linux and fsc.
- **M7** — polish: full IR type-checker, more LLVM fixtures, better
  quotation error messages, dual-target `gpu disasm`.

## Relationship to neighbouring repos

This project is independent of `../fsc` and `../fsc-amd`. Those repos own
the bare-metal fsc operating system and its own Intel/AMD drivers. We
deliberately mirror the *shape* of their vfio-user backend (so that
artefacts and harness scripts feel familiar across the three repos) but
share no code. The two backends co-exist because they serve different
audiences: fsc-amd's serves the fsc OS's own driver against a fake AMD
device; ours serves Linux's amdgpu (or, currently, a small custom FSCP
ABI) against a backend that *executes* shader bytecode through this
project's emulator.

The F# quotation frontend mirrors the shape of
`../browser/renderer/GlslCompiler.fs`, which compiles the same flavour
of quotation to GLSL ES for browser rendering. Same idea, different
backend.
