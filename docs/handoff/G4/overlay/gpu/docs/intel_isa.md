# Intel Gen12 / Xe-LP EU ISA notes

## Target picks

| Property               | Value                                          |
| ---------------------- | ---------------------------------------------- |
| ISA family             | Gen12 (Xe-LP), Tigerlake / Alder Lake-S iGPU   |
| Mesa generation flag   | `GFX_VER == 12`                                |
| PCI ID this aligns to  | `8086:4680` (matches `fsc` shim, Alder Lake-S) |
| SIMD shape             | per-thread SIMD8 / SIMD16 / SIMD32             |
| GRF width              | 32 bytes (= 8 dwords)                          |
| GRF count              | up to 128 per thread                           |
| Endianness             | little                                         |
| Instruction width      | 128-bit native, 64-bit "compact"               |

## Primary references

- Intel Iris Xe / UHD Graphics Open Source PRM, volumes covering EU ISA.
  The Tigerlake PRM PDFs at `cdrdv2-public.intel.com/703052/...` are the
  canonical published source.
- Mesa source (`intel/external-mesa` mirror, since the Mesa GitLab is gated
  by Anubis): `src/intel/compiler/brw_eu_defines.h` and `brw_inst.h` are the
  most accurate machine-readable references. When the PRM and Mesa disagree,
  Mesa is right.
- Intel "Introduction to GEN Assembly" — useful prose intro, although Intel
  blocks the article from automated fetches (HTTP 403). Mirrors exist.
- Intel Graphics Compiler `intel-graphics-compiler/documentation/visa/` —
  this is the *virtual* ISA layer that IGC and Mesa's "elk" / new compiler
  produce, then finalize down to Gen12 EU. We will not target vISA directly,
  but it is a useful reference for what the lowering looks like.

## Big picture (relative to AMD GCN)

Gen12 EUs are explicit-SIMD machines, not the implicit-wave64 model AMD uses:

- An EU thread is a *single* program. The exec size on each instruction
  (SIMD1 .. SIMD32) tells the hardware how many lanes participate. So
  "SIMD16" means each instruction operates on 16 lanes of data; the thread
  itself is one instruction stream.
- Mesa picks the dispatch width per shader (often SIMD16 for fragment, SIMD8
  for vertex). Our first slice targets SIMD16, which is the Mesa default for
  most graphics shaders on Xe-LP.
- There is no AMD-style scalar register file. All operations are vectorised
  by the exec size and operand region descriptor.
- Memory ops go through the "send" instruction, which dispatches a message
  to a *shared function* (sampler, dataport, URB, render cache). The
  emulator must understand send descriptors to model anything other than ALU.

## Instruction word: native 128-bit form (Gen12+)

Bit ranges below are taken from `brw_inst.h` in Mesa's mirror. The
instruction is little-endian-packed, so bit 0 is byte 0 LSB.

| Field                 | Bits      |
| --------------------- | --------- |
| Opcode                | 6:0       |
| Debug ctrl            | 7         |
| SWSB software scoreb. | 15:8      |
| Exec size             | 18:16     |
| Predicate control     | 27:24     |
| Predicate invert      | 28        |
| Address mode (dst)    | 35        |
| Dst hardware type     | 39:36     |
| Src0 hardware type    | 43:40     |
| Src0 register file lo | 46        |
| Src1 register file lo | 47        |
| Dst horizontal stride | 49:48     |
| Dst register file     | 50        |
| Dst sub-reg number    | 55:51     |
| Dst register number   | 63:56     |
| Src0 horizontal stride| 65:64     |
| Src0 register file hi | 66        |
| Src0 sub-reg number   | 71:67     |
| Src0 register number  | 79:72     |
| Src0 address mode     | 80        |
| Src0 vertical stride  | 87:84     |
| Src1 hardware type    | 91:88     |
| Cond. modifier        | 95:92     |
| Src1 horizontal stride| 97:96     |
| Src1 register file hi | 98        |
| Src1 sub-reg number   | 103:99    |
| Src1 register number  | 111:104   |
| Src1 address mode     | 112       |
| Src1 vertical stride  | 119:116   |

Three notable Gen12 facts the encoder/decoder must respect:

- The register file fields are *split* across two bit positions for sources
  (e.g. src0 = `{bit 66, bit 46}`). The Mesa accessors hide this; the table
  above is the raw layout.
- **SWSB (Software Scoreboard) is mandatory.** Gen12 removed the hardware
  scoreboard. Every instruction must carry an 8-bit SWSB field declaring
  its data-hazard relationship to prior ops. The compiler is responsible.
  Our emulator will start by treating SWSB as advisory (every instruction
  retires fully before the next), which is incorrect in latency terms but
  correct in observable values.
- The compaction tables (`brw_compact_inst_*`) are *generation specific*.
  Gen12 has new compaction tables vs Gen11. The compact 64-bit form looks
  up immediate fields through these tables.

## Instruction word: compact 64-bit form

| Field                       | Bits  |
| --------------------------- | ----- |
| Opcode                      | 6:0   |
| Debug ctrl                  | 7     |
| SWSB                        | 15:8  |
| Dst register number         | 23:16 |
| Control index               | 28:24 |
| Datatype index              | 34:30 |
| Sub-register index          | 39:35 |
| Src0 register number        | 47:40 |
| Src1 register number        | 63:56 |
| (more, table-resolved)      | ...   |

`Control index`, `datatype index`, `sub-register index` are indices into
generation-specific compaction tables that the decoder must store.

## Opcodes

From Mesa `brw_eu_defines.h`. Hardware opcodes Gen12 uses (the same field is
overloaded with software-only opcodes in Mesa, which we ignore):

```
MOV  SEL  NOT  AND  OR  XOR  SHR  SHL  ASR
CMP  CMPN  CSEL
JMPI  IF  ELSE  ENDIF  WHILE  BREAK  CONTINUE  HALT
CALL  RET  SEND  SENDC  SENDS  SENDSC
MATH  ADD  MUL  AVG  FRC  RNDU  RNDD  RNDE  RNDZ
MAC  MACH  LZD  SAD2  SADA2
DP4  DPH  DP3  DP2  LINE  PLN  MAD  LRP
NOP
```

`MAD` is the canonical fused-multiply-add; `LRP` is `a*x + (1-a)*y`. `MATH`
dispatches to a unary/binary set chosen by an immediate (sin/cos/log/exp/
sqrt/rcp/rsqrt). On Xe-LP the math unit is on the EU itself.

## Register files

| File | Code | Notes                                                       |
| ---- | ---- | ----------------------------------------------------------- |
| ARF  | 0    | Architecture (a0 address, acc accumulator, f0/f1 flags...)  |
| GRF  | 1    | 128 × 32-byte general registers per thread (`r0..r127`)     |
| MRF  | 2    | Legacy, *removed on Gen12*. Send uses GRFs directly.        |
| IMM  | 3    | Immediate; encoded in source descriptor                     |

- `r0` is the dispatch header (workgroup ID, scratch base, etc.). Source of
  thread setup info.
- The acc registers (acc0..acc7) hold extra precision for multiply chains.

## Exec sizes

| Mnemonic       | Encoding |
| -------------- | -------- |
| `SIMD1`        | 0        |
| `SIMD2`        | 1        |
| `SIMD4`        | 2        |
| `SIMD8`        | 3        |
| `SIMD16`       | 4        |
| `SIMD32`       | 5        |

Per-instruction exec size + per-operand "region" (vertical stride, width,
horizontal stride) is the GEN equivalent of an AMD VOP swizzle.

## Predication and conditional modifiers

Predicate sources `f0`/`f1` flag registers (in ARF). `PRED_NORMAL` uses the
single flag bit; the `ALIGN1_ANY*` / `ALIGN1_ALL*` variants check across a
group of lanes (Mesa enums 2..13).

Conditional modifier values:

```
NONE=0  Z/EQ=1  NZ/NEQ=2  G=3  GE=4  L=5  LE=6  O=8  U=9
```

`CMP` writes the flag and (optionally) the destination; most ALU ops can
also set the flag via the cond. modifier in the same instruction.

## Send messages

Memory access is `send dst, payload, sfid, mdesc, ex_desc`. The descriptor
fields encode message length, response length, message-type (sampler op,
dataport address, URB read/write, …), and SLM/L1/L3 cacheability.

Shared-function IDs (SFID) we care about for compute first:

| SFID                       | Code | Use                                             |
| -------------------------- | ---- | ----------------------------------------------- |
| NULL                       | 0    | Null sink                                       |
| SAMPLER                    | 2    | Texture sample / fetch                          |
| URB                        | 6    | Unified Return Buffer (graphics)                |
| GEN7_DATAPORT_DATA_CACHE   | 10   | Untyped data port (typical compute path)        |
| HSW_DATAPORT_DATA_CACHE_1  | 12   | Newer untyped/typed cache for atomics, A64      |
| THREAD_SPAWNER             | 7    | EOT to retire the thread                        |

For Xe-LP compute, the SLM/global access path is SFID 10/12 with an
"A64 untyped block read/write" message. The thread retires by sending an
EOT to SFID 7 (or via the SENDS/SENDSC instruction with the EOT bit).

## Thread retirement (EOT)

A Gen EU thread must terminate by issuing a `send` with the EOT bit set,
typically to the thread-spawner SFID. There is no `s_endpgm`-style 1-byte
terminator like GCN. The emulator therefore decodes the EOT flag on every
send and uses it as the stop condition.

## What the emulator needs first

For a SIMD16 compute thread that does `c[i] = a[i] + b[i]`:

- Decode/encode of the 128-bit native form, ignoring compaction.
- ALU: `MOV`, `ADD`, `MUL`, `MAD`, `SHL`, `SHR`.
- Flow: `IF/ELSE/ENDIF` and the per-channel mask stack the EU emulates.
- One send variant: A64 untyped dword block read and dword block write via
  SFID 12. This is what Mesa emits for `__global int *` access.
- The EOT-tagged send to SFID 7.

That keeps the first emulator slice scoped. Compaction, math-unit
dispatch, and the sampler can be added when the frontend needs them.

## Why we have less of a clean local oracle than for AMD

LLVM has a first-party `amdgcn` backend with `llvm-mc -mcpu=gfx803`, so for
AMD we can produce real Polaris bytecode locally and use it as ground truth
(see `tests/vadd_gfx803.{ll,s,o,dis}`). Intel does not ship an analogous
target in upstream LLVM. The realistic options:

1. Use Mesa's `intel_clc` / `intel_dump_gpu` to capture the assembled native
   binary while running a real Vulkan shader on the host iGPU. Requires
   `INTEL_DEBUG=vs,fs,cs` and a working anv/iris.
2. Use Intel Graphics Compiler (`igc`) to compile a SPIR-V kernel to native
   binary directly.
3. Write our own assembler/disassembler from the encoding table above, and
   spot-check against published Mesa disassembly snippets.

Option 3 is what this project starts with. Options 1/2 become possible once
we have someone's local iGPU on hand for cross-checking.

## Status (Mesa as the oracle)

Option 3 above was superseded: Mesa 26.3.2 built from source gives a local
oracle after all.

- `tools/intel/build_brwc.sh` builds `brwc`, an offline driver for Mesa's
  brw compiler (`tools/intel/brwc.cpp`: SPIR-V → NIR → anv-like lowering →
  `brw_compile`, for 8086:4680). `tools/intel/build_corpus.sh` compiles
  `tests/intel/corpus/*.comp` at SIMD8/16/32 and records gentool's
  disassembly as `.dis`.
- `src/Intel/Gen12Decode.fs` + `Gen12Print.fs`: disassembly byte-identical
  to `gentool disasm -p adl` (default, `--hex`, `-v`) on the whole corpus,
  minus gentool's validator `ERROR:` lines.
- `src/Intel/Gen12Encode.fs`: Xe encoder (inverse of the decoder, port of
  `gen_encoding.cpp`) and the JIP/UIP fill pass (`gen_control_flow.cpp`).
  Every corpus instruction re-encodes bit-exactly. No compaction.
- `src/Intel/Gen12Emu.fs`: EU emulator (thread groups, barriers, SLM,
  scratch, HDC0/HDC1/HDC_RO messages, typed images, A64, atomics). All
  corpus kernels match CPU references. `EuState.StrictSwsb` (on in every
  test harness run) faults on any SWSB hazard real hardware would not
  serialise: a read/write of a register with an in-flight in-order write
  not covered by a RegDist wait (distance <= 10), a read of an out-of-order
  (send/math) destination without `$n.dst`, an overwrite of an in-flight
  send/math source without `$n.src`, an unordered instruction without SET,
  or SET on an in-order one. Waits on masked instructions that run with
  every channel disabled are ignored (Wa_1407528679). Mesa's whole corpus is
  hazard-free under it; with waits stripped (`IntelTests.stripSwsbWaits`)
  every corpus and backend kernel faults. `Gpu swsb-sweep <simd>` strips
  each corpus wait in turn and reports how many are detected (the rest are
  redundant: read-after-read payload syncs, transitive RegDists).
- `src/Intel/Gen12Swsb.fs`: SWSB scheduler (Mesa's brw_lower_scoreboard
  model for Gfx12.0): one in-order pipe with RegDist (capped at 7, horizon
  10), SBIDs round-robin over 16 for send/math, at most one wait baked into
  an instruction and the rest as `sync.nop`, NoMask producers waited from a
  `(W) sync.nop`. Control flow is structural: branches carry `@1`, a
  `(W) sync.allwr` precedes WHILE/BREAK/CONT, the else arm starts from the
  merge of the IF and then-arm states (divergent SIMD runs both), ENDIF
  merges both arms.
- `src/IntelBackend.fs`: IR → Gen12 compute kernels with brw's thread ABI
  (r0 header; r1.0 = per-thread subgroup index, so
  CrossThreadConstantDataReadLength = 0, ConstantUrbEntryReadLength = 1;
  binding b = BTI b). SIMD8/16/32 (`Options.Simd`; 0 = widest without
  spills); SIMD32 splits ALU into M0/M16 halves and sends per half like brw.
  Virtual registers + linear-scan allocation (intervals extended over
  loops) with spilling to scratch through stateless (BTI 253) oword block
  messages and a scratch header (copy of r0.3[3:0] and r0.5[31:10]), as Mesa
  does on Gfx12.0. Messages: untyped read/write (buffers; SLM = BTI 254),
  untyped atomics with return (add/and/or/xor/xchg, signed and unsigned
  min/max), typed read/write per SIMD8 slot group (images), and the barrier
  sequence (SLM fence, gateway barrier, `sync.bar`).
  `tools/intel/check_backend.sh <gentool> <dir>` checks every backend test
  kernel (all widths) against gentool: disassembly, validator, `gentool asm`
  round-trip. 182 kernels, 0 mismatches.

- `src/Intel/Gen12Math.fs`: the float numerics the PRM documents for
  Gfx12.0 (DG1 Vol 9 / Vol 2a; special-value tables from KBL Vol 7; INT DIV
  by zero from G45 Vol 4; copies under the G4 scratch `dl/prm/`).
  - Extended math results are not exact. Each lands at a deterministic
    pseudo-random point inside the documented bound: INV and SQRT 1 ULP;
    RSQ and EXP 3 ULP; LOG 2^-21 (absolute on [0.5, 2], relative
    elsewhere); SIN/COS 0.0008 absolute within +/-32767 pi; FDIV =
    a * INV(b); POW = EXP(b * LOG(a)).
  - Special values (zeros, denormals, infinities, NaN, negatives) follow
    the PRM tables, in both IEEE and ALT mode.
  - Unsupported forms report Unsupported: MATH outside RNE, FDIV in ALT
    mode, and INT DIV wider than SIMD8, with source modifiers, or with
    the two-register quotient+remainder form.
  - cr0.0[5:4] rounding modes apply to ADD, MUL and MAD, using the PRM's
    overflow rule.
  - cr0.0[0] ALT mode maps inputs and results.
  - cr0.0[11] selects IEEE min/max with an sNaN source.
  - Denormal flushing follows cr0.0[7]/[10]/[6]; ALT always flushes.
  - `EuState.ExactMath` turns the approximation off, for debugging only.
- The backend lowers integer Div/Rem to math INT DIV (quotient /
  remainder) in SIMD8 pieces, as brw does.

Known gaps: sampler/URB/LSC messages, DF ALU, JMPI and bindless-offset
semantics unverified, CCS ignored, the exact hardware bits of approximate
math (only the documented envelope is modelled), the bit pattern of
generated NaNs, mixed-mode (HF/F) denormal rules, SWSB
does not track flag registers or indirect operands (the backend uses
neither across a dependency), the scheduler and allocator are simple
(structural control flow; spills fill/store around every use).

## Gfx12.5 (DG2 / Arc, Xe-HPG)

`Gen12Types.gfx125` selects the Gfx12.5 variants; Mesa is again the oracle
(`tools/intel/build_corpus.sh <brwc> <gentool> <work> dg2` compiles the same
corpus for 8086:56A5 into `tests/intel/corpus/gen125`, reference text from
`gentool disasm -p dg2`). Differences from Gfx12.0 handled so far:

- SWSB: a RegDist names the in-order pipe it counts in (`F@`, `I@`, `L@`,
  `A@` = all pipes; no letter = the instruction's own pipe); encodings 0x10 /
  0x18 / 0x50 / 0x8 | dist. SBIDs are still 16 (32 only from Xe2).
- Compaction: `genx125_tables` replace src0/src1 and the 3-src control
  (incl. the wider 125 control field bits 49:48) and source tables.
- Sends: ExBSO (bit 39) and, with a register ex_desc, an explicit src1
  length (bits 103:99); src1 lengths are printed whenever ex_desc is an
  immediate. UGM/SLM/TGM messages are LSC (`load.ugm.d32.a32.bti[1]` ...,
  cache control desc[19:17]); Mesa uses them instead of HDC on DG2.
- EOT goes through the message gateway (`send.gtwy`), not the thread spawner.

Status: disassembly is byte-identical to gentool on the whole gen125 corpus
and every instruction re-encodes bit-exactly (`gen125_*` tests;
`tools/intel/test_intel.sh`). Mesa 26.3.2's encoder writes the Xe2 value 0x20
for an `L@` pipe; we encode 0x50, which is what gen_swsb_decode reads on
Gfx12.5 (DG2 has no 64-bit ALU, so Mesa never emits one there).
### Gfx12.5 execution (Gen12Emu with `EuState.Dev = gfx125`)

- Decoding uses the Gfx12.5 compaction tables.
- LSC messages (`send.ugm` / `send.slm`): load / store (vector, cmask and
  transposed block forms), all 32/64-bit atomics, fences; BTI, SS, BSS and
  flat addressing; immediate base offsets are rejected (Xe2+ only). An SS
  surface of type SURFTYPE_SCRATCH addresses `base + slot * pitch + offset`
  (the per-thread scratch Mesa reaches through `r0.5`).
- Threads end with EOT to the message gateway (Gfx12.0: thread spawner);
  the other EOT target is reported as unsupported.
- Strict SWSB models the three in-order pipes (Gen12Decode.execPipe125 /
  syncPipe125, after Mesa's inferred_exec_pipe / inferred_sync_pipe):
  per-pipe RegDist (`F@`/`I@`/`L@`, `A@` on all pipes, no letter = the pipe
  of the source types, none on a send), producers complete 10 (long pipe
  14) back on their own pipe, WaW/WaR safe only within a pipe, flag
  dependencies across pipes. A predicate is sampled at issue, so a
  predicated send does not keep its flag busy.
- Thread payload (Gen12Payload.computeThreadGrf125): r0 (group IDs,
  r0.2[7:0] thread index, r0.5 scratch surface), hardware local IDs (Emit
  Local X/XY/XYZ, walk orders 0-5 in the Linear tile layout), inline data,
  then indirect (cross-thread) data. The TileY32bpe local-ID order is not
  publicly documented and is only accepted for one-row groups.

All 14 Mesa DG2 corpus kernels x SIMD8/16/32 run bit-exact against their CPU
references under strict Gfx12.5 SWSB (`gen125_emu_*`), and stripping their
waits is always caught (`gen125_strict_swsb_detects_stripped_waits`).

### Gfx12.5 code generation

- `Gen12Swsb.scheduleFor gfx125` annotates for the three pipes: a wait names
  its pipe (A@ when dependencies span pipes), WaW/WaR and flags across pipes
  get waits, a RegDist is never combined with an SBID set on a send (that
  form has no pipe on Gfx12.5), branches carry A@1. Both schedulers rely on
  "setting a busy SBID stalls" only for NoMask setters: a masked send/math
  with every channel off does nothing (found by re-scheduling Mesa's
  floatmath SIMD32; `gen12*_swsb_scheduler_reschedules_mesa_corpus` run
  every corpus kernel the scheduler accepts with only our annotations).
- `IntelBackend.compileKernelFor gfx125`: LSC loads/stores/atomics for
  buffers (BTI) and SLM (flat), HDC1 typed messages for images, SLM fence +
  Gfx12.5 barrier payload (r0.2[31:24] into m0.2[31:24] and [23:16]), EOT
  to the gateway, thread index from r0.2[7:0], GKP version 2. Spilling is not
  supported on Gfx12.5 yet. Every backend test kernel runs bit-exact on the
  Gfx12.5 emulator under strict SWSB (`gen125_backend_*`).
