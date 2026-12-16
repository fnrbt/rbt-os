# Wave set AG/1216-090550-61040

- status: PENDING (queued); never gated
- submitted: 2026-12-16 09:05:50
- base baseline: 81e8c92f89e881e1
- --after: G4b
- files: 13 changed

## Description

AG set 1: AMD gfx9 (Vega: Raven/Picasso gfx902, Renoir gfx90c) in gpu/, gfx8 kept. New files only + 3 lines in gpu/src/Gpu.fsproj (Compile AmdLlvm.fs, AmdGfx9Backend.fs after IntelBackend.fs; ProjectReference Amd/Gpu.Amd.fsproj). No Ir.fs change (agreed with G4). (1) gpu/src/Amd (Gpu.Amd library, NativeAOT-safe, no Gpu.fsproj dependency): AmdTables.fs = gfx8+gfx9 opcode/operand tables derived from LLVM 21.1.8 by tools/amd/gen_tables.py (one probe per opcode, llvm-mc/objdump); AmdIsa.fs = table-driven encoder/decoder/printer matching llvm-objdump (SOP*/SMEM/VOP1/2/C/3/3P/SDWA/DPP/DS/FLAT/GLOBAL/SCRATCH/MUBUF); AmdEmu9.fs = deterministic resumable wave64 emulator at register level (COMPUTE_PGM/RSRC1/RSRC2/USER_DATA/NUM_THREAD/START/DIM, SH_MEM_BASES apertures; IGpuMem span Read/Write raising GpuFault; start + Step(budget) -> Running|Completed|Fault(va,write,pc)|Hung), API agreed with AV for fakeamd's MEC; AmdPackage.fs = GKA v1 package (gpu/docs/gka.md). Tool/ = amdtool disasm|fuzz|llvmdis. (2) gpu/src/AmdGfx9Backend.fs: Gpu.Ir compute kernel -> gfx9 code (uniformity analysis SGPR/VGPR, lane-mask If, waitcnt tracking, linear-scan regs); AmdLlvm.fs: Gpu.Ir -> LLVM IR (oracle path for llc gfx902). Verified offline: all 12 G4 compositor kernels (G4 ov4) bit-exact on AmdEmu9 vs G4's Ref (40 cases each), and the same IR via llc gfx902 also bit-exact on AmdEmu9, our disassembly == llvm-objdump on both; that harness + os/gka_comp.fs follow as AG set 2 after G4's kernels 8-12 land. Claim gpu/tools/amd/check.sh: tables == LLVM-derived (when LLVM 21.1.8), fuzz vs llvm-objdump gfx9 3913/3913 and gfx8 3040/3040 LLVM-accepted random encodings (text, length, re-encode bytes), llvmdis of all gpu/tests/*.ll via llc gfx902+gfx803 0 diffs. Builds with dn --artifacts-path under .cache/amdcheck; needs /usr/bin LLVM 21 (llc, llvm-mc, llvm-objdump, llvm-objcopy). (resubmit: check.sh now builds in a fresh per-run mktemp dir under .cache, removed on PASS)

## Claims (tests)

    gpu/tools/amd/check.sh

## Selftest of this exact set

PASS 2026-12-16 09:05:41 in selftest-AG-1216-084550

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
