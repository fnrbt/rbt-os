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
