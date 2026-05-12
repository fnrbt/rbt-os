# Compilation pipeline

## Shape

```
F# quotation  ─►  Gpu.Ir  ─►  GCN3 / Gen12 native bytecode
     │              │                       │
     │              ▼                       ▼
     │      reference interp        software emulator
     │              │                       │
     └──────────────┴───────────► output equivalence test
```

There are three independent "languages" in the pipeline and three independent
evaluators. The validation invariant: all evaluators agree on the result of
a kernel given the same inputs.

## Stages

### Frontend: F# quotation → Gpu.Ir

The renderer at `../browser/renderer/GlslCompiler.fs` already lowers a
restricted subset of F# quotations to GLSL ES text. We follow its shape but
build `Gpu.Ir.Block` values instead of strings.

Subset accepted by the first frontend:

- `vec2`/`vec3`/`vec4` of `float32` (record types, like the renderer).
- Scalar `float32`, `int32`, `uint32`, `bool`.
- `mkVec{2,3,4}` constructors.
- `op_Addition`, `op_Subtraction`, `op_Multiply` on numeric and vec types.
- `Gpu.GpuMath.{dot,length,mix,clamp,floor,sqrt,abs,step,fract,min,max,sin,cos,exp2,log2}`.
- `PropertyGet` for `.x`/`.y`/`.z`/`.w` swizzles.
- `LoadInput` / `StoreOutput` via decorated functions: `input<T>(i)`,
  `output(i, v)`.
- `LoadUniform` via `uniform<T>(set, binding)`.
- `LoadBuffer` / `StoreBuffer` for `__global` pointers.
- `If`, `Loop`, `Break`, `Continue` (translated from F# `if/then/else`,
  `while`/`for`/`mutable`).

Out of scope for first cut: textures (later), function calls (inlined),
divergent dynamic indexing.

### Mid: Gpu.Ir validation and lowering

Two passes:

1. **Validator**: types match, every value defined-before-use, every Ptr
   load matches the declared element type.
2. **Lane lowering**: pick a wave size for the backend and turn high-level
   ops into lane-aware shapes (e.g. `Compose [a;b;c;d]` into a single VOP3
   for AMD, or a 4-wide region descriptor on Intel). This is the only place
   that knows about the backend's preferred SIMD width.

### Backend: AMD GCN3

- Maps IR ops to GCN3 instructions per `docs/amd_isa.md`.
- Emits the amdhsa code-object layout (ELF wrapper, kernel descriptor,
  `.amdhsa_*` metadata) to match the LLVM toolchain.
- Validated by:
  - decode round-trip (emit → our decoder → re-encode → bit-identical),
  - text round-trip (our disassembly == `llvm-objdump -d --mcpu=gfx803`),
  - execution round-trip (our emulator runs the bytes; output matches the
    IR reference interpreter).

### Backend: Intel Gen12

- Maps IR ops to Gen12 EU instructions per `docs/intel_isa.md`.
- Emits 128-bit native instructions only (compaction comes later).
- Validated by:
  - decode round-trip,
  - emulator output matches the IR reference interpreter,
  - text round-trip against Mesa where we can capture a real Mesa
    disassembly for the same source (deferred until iGPU available).

### Reference: GLSL/SPIR-V emitter (optional sanity)

`src/Glsl.fs` emits GLSL ES from IR. Useful because we can pass it through
`glslangValidator` (when installed) as a structural sanity check before
worrying about hardware ISAs. Not on the critical path.

## Emulator design

All emulators are *interpreters*, not JITs. The lever they share:

- Flat byte-addressable memory (`byte[]`), with the kernel's pointer
  arguments resolved at launch time to offsets in that buffer.
- Wave / thread state held in a `record` per dispatched wave / EU thread.
- Per-instruction step function with no I/O. Errors are explicit
  `Result<_,_>` returns so bugs in encodings produce diagnostics, not
  exceptions.

Differences:

- **GCN3**: state is `Wavefront { Sgpr: uint32[]; Vgpr: uint32[64,256];
  Exec: uint64; Vcc: uint64; Scc: bool; Pc: int }`. Memory ops apply
  per-lane.
- **Gen12**: state is `Thread { Grf: byte[128 * 32]; A0,Acc,Flag arf;
  CtrlStack: ... }`. Region descriptors decide how the byte view is
  read/written.

## Validation harness

A single `Tests.fs` driver:

1. Defines a kernel either by:
   - a literal IR `Kernel`, or
   - a literal `uint32 []` (real LLVM/Mesa-emitted bytes).
2. Defines inputs as plain `int[]` / `float32[]`.
3. Computes expected outputs with a CPU reference.
4. Runs every evaluator that supports the input form and asserts agreement.

For the first slice, the canonical test is:

- Inputs: 16 `int32`s `a`, 16 `int32`s `b`.
- Expected: `c[i] = a[i] + b[i]`.
- Evaluators that must agree:
  - CPU reference (trivial F# loop).
  - GCN3 emulator running `tests/vadd_gfx803.o` (real LLVM bytes).
  - GCN3 emulator running our emitter's bytes from the IR.
  - IR reference interpreter.
  - (later) Gen12 emulator running our emitter's bytes.

## What lives where in `src/`

| Module          | Owns                                                       |
| --------------- | ---------------------------------------------------------- |
| `Ir.fs`         | IR types, builder.                                         |
| `Quotation.fs`  | F# quotation → IR frontend.                                |
| `Glsl.fs`       | IR → GLSL ES emitter (optional baseline).                  |
| `AmdGcn3.fs`    | GCN3 decode/encode tables, ELF/amdhsa wrapping.            |
| `IntelGen12.fs` | Gen12 decode/encode tables.                                |
| `AmdEmu.fs`     | GCN3 wavefront emulator.                                   |
| `IntelEmu.fs`   | Gen12 EU thread emulator.                                  |
| `Tests.fs`      | In-process test harness (no xunit).                        |
| `Program.fs`    | CLI entry: `gpu test`, later `gpu emit`, `gpu disasm`.     |
