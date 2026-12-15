---
name: gpu-compute-project
description: "../gpu is the sibling F# compute-kernel project (IR → AMD GCN3 working, Intel Gen12 stubbed); will converge with fsc's Intel model later"
metadata:
  node_type: memory
  type: project
  originSessionId: 41392710-c308-4c7b-8992-b85d953b8361
  modified: 2026-12-15T02:12:09.035Z
---

`/home/dave/Dev/gpu`: F# quotation → SSA IR → AMD GCN3 (byte-identical to LLVM gfx803, wave64 emulator, Linux-in-QEMU E2E via Python fake-AMD), plus SPIR-V backend. Intel Gen12/Xe-LP (8086:4680, same as fakegpu model) is only notes (`docs/intel_isa.md`) + stubs (IntelGen12.fs, IntelEmu.fs).

User decision 2026-12-14: keep focus on the fsc OS Intel *display* path; the two projects will "work toward each other eventually" — fill in the Intel Gen12 backend/emulator in ../gpu when the fsc work reaches GPU acceleration (batch buffers in fakegpu/Core/Gt.fs, which currently skips them). Oracle idea for that phase: Mesa iris/anv compute in the Linux guest vs llvmpipe. See [[fakegpu-intel-emulator]].
