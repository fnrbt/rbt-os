# gpu

GPU ISA compilation and emulation for Intel and AMD, built as the next phase
of work after the fake-GPU and real-driver experiments in `../fsc` (Intel) and
`../fsc-amd` (AMD). Where those projects make Linux's `i915` and `amdgpu` bind
to an emulated device and let the fsc OS drive a framebuffer, this project
goes up the stack: we want to take a shader/compute program, compile it to
real Intel and AMD GPU bytecode, and execute it in a software emulator that
matches the per-vendor ISA semantics. The Linux side is the comparison
oracle — same input, real driver, real GPU vs. our emulator.

## Why this exists

The fsc and fsc-amd projects have, between them, gotten:

- vfio-user fake PCI display devices for fake-Intel (8086:4680) and fake-AMD
  (1002:67df) accepted by Linux `i915` and `amdgpu`.
- enough Intel display power, PLL, PCU, DBuf, fuse, vblank, IRQ shims that
  i915 reaches `SETCRTC` and the scanout sniffer reports a valid checksum.
- enough Polaris ATOM ROM, GMC/IH/GFX/SDMA/VKMS shimming that `amdgpu`
  initializes and creates `amdgpudrmfb`, with the PM4 and SDMA shims passing
  ring/IB tests.

But none of that runs GPU shaders. The scanout is a CPU-filled buffer. To
build a real graphics or compute stack on the fsc OS we need:

1. A way to take a shader (graphics or compute) and lower it to the
   per-generation hardware ISA.
2. A software model of that hardware that executes ISA bytecode faithfully
   enough that we can find bugs without firing up real GPU hardware.
3. Cross-checks: compare emulator output against `mesa`'s ISA disassembly,
   against `llvm`/`clang -target amdgcn`, and ultimately against the real
   hardware running the same shader through OpenCL or Vulkan.

This project is that piece. It's deliberately separate from fsc/fsc-amd
because the agents working those repos shouldn't be touched (per user) and
because the compilation/emulation work is naturally a host-side .NET program,
not part of the bare-metal OS.

## Scope

- **Frontends**:
  - F# quotations, in the style of `../browser/renderer/GlslCompiler.fs` (the
    renderer already lowers F# quotations to GLSL ES; we lower the same shape
    of quotation to our IR and then to vendor ISAs).
  - Possibly SPIR-V or GLSL via Mesa as input later, so we can use Mesa's
    optimised shader IR as a comparison oracle.
- **Targets**:
  - **AMD GCN3 / GFX8 (Polaris10, 1002:67df)** — matches `fsc-amd`.
  - **Intel Gen12 / Xe-LP (Alder Lake-S, 8086:4680)** — matches `fsc`.
- **Output abstract format**: an SSA-ish typed IR (`Gpu.Ir`) lives between
  the F# quotation frontend and the per-vendor backends; it is the project's
  own intermediate representation, not GLSL or SPIR-V (although we may use
  those as round-trip baselines).
- **Emulators**: per-vendor software emulators that decode the same
  instruction encodings the silicon does, so they can be driven from real
  Mesa / LLVM output, not just from our own emitter.

## Non-scope (for now)

- Real hardware execution.
- Vulkan/OpenGL driver — only the *shader* part of those APIs is in scope.
- Anything in `../fsc` or `../fsc-amd` itself. We do not edit those repos.
- The custom fsc F# compiler — this project uses plain `dotnet` and
  `FSharp.Core`.

## Layout

```
docs/        — specs, plans, ISA notes (long-form)
notes/       — short-form notes, scratch findings
src/         — F# .NET project (Gpu.fsproj)
tests/       — placeholder for future test data (shaders, expected bytecode)
tools/       — host-side helpers (Mesa drivers, LLVM, etc.)
```

## Build and run

```sh
dotnet build src/Gpu.fsproj
dotnet run --project src/Gpu.fsproj -- test
```

## Status

See `docs/plan.md` for the phased plan and current state.
