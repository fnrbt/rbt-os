# Plan and tracker

## North star

A scalar quotation-defined kernel — e.g. `c[i] <- a[i] + b[i]` — can be
compiled by this project to:

- our own IR (`Gpu.Ir`),
- AMD GCN3 (Polaris10) bytecode that runs both in our software emulator and
  through `clang -target amdgcn -mcpu=polaris10` (i.e. the same encoding the
  hardware would accept),
- Intel Gen12 (Alder Lake-S Xe-LP) bytecode that runs in our software
  emulator and matches what Mesa's `intel/compiler` produces for the same
  input.

Outputs are validated against (a) a scalar CPU reference and (b) the Linux
toolchain's ISA disassembly. When the fsc/fsc-amd projects reach the point of
submitting batch buffers with shader pointers, the same emitter can feed them.

## Phases

### Phase 0 — scaffolding (done)
- [x] dotnet F# project, builds clean.
- [x] Stub modules for IR, frontend, backends, emulators.
- [x] Tiny self-test runner so CI is one command (`dotnet run -- test`).

### Phase 1 — IR foundations
- [ ] IR pretty-printer (so the rest of the work is debuggable).
- [ ] IR validation pass: types check, SSA uses dominate defs.
- [ ] Reference scalar interpreter for the IR (used to define semantics; both
      vendor backends must match it for the validation suite).
- [ ] First real frontend kernel: vector add via F# quotations.

### Phase 2 — AMD GCN3 first
- [ ] Pull the AMD GCN3 ISA reference and write `docs/amd_isa.md`.
- [ ] Hand-assemble a `kernel void add(int *a,int *b,int *c)` in GCN3 from
      the reference, write it as a literal `uint32 []` in F#.
- [ ] GCN3 disassembler: walk a `uint32 []`, print mnemonic. Validate against
      `llvm-mc -disassemble -triple amdgcn -mcpu=polaris10`.
- [ ] GCN3 emulator: enough VOP/SOP/SMEM/FLAT/branching to execute the
      vector-add kernel for one wavefront on a flat memory image.
- [ ] GCN3 emitter: lower IR vector-add into the same bytes the hand-written
      kernel uses, round-trip through the disassembler.

### Phase 3 — Intel Gen12
- [ ] Pull the Gen12 PRM / Mesa intel/compiler and write `docs/intel_isa.md`.
- [ ] Hand-write a vector-add kernel in Gen12 EU assembly and assemble it
      with Mesa's tools (or by hand from the encoding tables).
- [ ] Gen12 disassembler + emulator + emitter, analogous to Phase 2.

### Phase 4 — F# quotation frontend
- [ ] Translate the subset of quotation patterns from
      `../browser/renderer/GlslCompiler.fs` (scalar/vec arithmetic, swizzles,
      `Gpu.GpuMath` builtins) into IR.
- [ ] Round-trip: same quotation → IR → GCN3, IR → Gen12, IR → GLSL.
- [ ] Validation: scalar interpreter and each vendor emulator must agree.

### Phase 5 — Linux cross-check
- [ ] `tools/llvm-gcn-roundtrip.sh`: compile the same source through
      `clang -target amdgcn`, disassemble, diff against our emitter's output.
- [ ] `tools/mesa-gen-roundtrip.sh`: same with Mesa's `intel/compiler` for
      Gen12.
- [ ] Optional: run the same kernel on the local machine's real GPU through
      OpenCL / Vulkan compute, compare to emulator. This is the strongest
      oracle but slowest to set up.

### Phase 6 — submission paths
- [ ] Document the AMD PM4 INDIRECT_BUFFER / SDMA path the `fsc-amd` shim
      already accepts, and the Intel batch / EXECLIST path the `fsc` shim is
      growing toward.
- [ ] Show that an emitted kernel can be wrapped in a PM4 dispatch packet
      that the `fsc-amd` PM4 shim would execute, without modifying that
      project.

## Trackers

| Area                       | Status   | Notes                                    |
| -------------------------- | -------- | ---------------------------------------- |
| dotnet build               | green    | net10.0, FSharp.Core only                |
| self-tests                 | 16/16    | inc. F# quotation → bytes == LLVM        |
| LLVM round-trip oracle     | green    | tools/llvm_roundtrip.sh + check_all.sh   |
| QEMU+Linux chassis         | green    | tools/qemu/{setup,build_initramfs,run}.sh|
| vfio-user fake-AMD         | partial  | + FSCP protocol; dispatch shells to F# emu   |
| Linux guest sees fake GPU  | green    | 1002:67df enumerated, handshake clean    |
| Linux→backend→emulator E2E | green    | vadd + branchy: 64-lane, incl. EXEC divergence |
| f32 arithmetic             | green    | M3 done; f32 vadd quotation → LLVM bytes |
| Branches / EXEC mask       | green    | M2 emulator done; LLVM branchy executes  |
| IR If / quotation if-else  | green    | M2 done; abs-via-quotation interprets    |
| LDS + s_barrier            | green    | M4 done; sum_reduce kernel runs E2E      |
| Uniform loops + SCC branch | green    | s_add_i32 + s_cmpk_lg_i32 + s_cbranch_scc1 |
| SPIR-V backend             | green    | M8 done; vadd quotation passes spirv-val |
| Unified GpuTarget.compile  | green    | AmdGcn3 / IntelGen12 / SpirV + detect    |
| F# quotation frontend      | seed     | Buf<T>, workitemX, +/-/*, .[i] get/set   |
| IR pretty-printer          | green    | Ir.Print.kernel                          |
| IR validator               | green    | use-before-def + binding checks          |
| IR interpreter             | partial  | scalar i32/u32/f32; vadd/saxpy shapes    |
| IR optimizer (CSE)         | green    | dedups Const/LoadBuiltin/Bin/Un          |
| IR → GCN3 lowering         | seed     | one pattern (pointwise binary op on i32[]) |
| AMD GCN3 disassembler      | partial  | SOPP/SMEM/VOP1/VOP2/VOP3a/FLAT           |
| AMD GCN3 emulator          | partial  | wave64 EXEC=all, flat memory, vadd+saxpy |
| AMD GCN3 encoder           | green    | byte-identical to LLVM on vadd + saxpy   |
| AMD GCN3 codegen (legacy)  | green    | hand-coded form (kept for parity tests)  |
| Intel Gen12 disassembler   | todo     | docs/intel_isa.md pending                |
| Intel Gen12 emulator       | todo     |                                          |
| Intel Gen12 emitter        | todo     |                                          |
| Quotation frontend         | stub     | mirrors renderer/GlslCompiler.fs         |
| GLSL emitter (baseline)    | stub     |                                          |
| LLVM amdgcn round-trip     | todo     | tools/                                   |
| Mesa Gen12 round-trip      | todo     | tools/                                   |

## Open questions

- **Wavefront size.** GCN3 is wave64 (always). Gen12 supports SIMD8/16/32 per
  thread. The IR is wave-implicit, so the backends pick a default. Start with
  wave64 on AMD and SIMD16 on Intel (matches Mesa's default for graphics).
- **Reconvergence semantics.** AMD uses EXEC masks; Intel uses JIP/UIP hints
  with a per-thread control flow stack. The IR uses structured if/loop and
  the backends fall out from there.
- **Memory model.** First cut: flat byte-addressed memory, no caches. Real
  AMD has VMEM/SMEM/LDS distinctions; real Intel has the dataport message
  family. We'll fake these as flat for the emulator and only model their
  observable behavior (latency, ordering) when a test demands it.
- **Where bytecode actually runs in fsc.** GCN3 hardware fetches code at a
  GPU VA. The fsc-amd PM4 shim today completes PM4 packets without executing
  them. Bridging this — having the shim *execute* shader bytecode through
  our emulator — is a Phase-6 experiment that requires the fsc-amd repo's
  cooperation, so we plan around it but don't push there.
