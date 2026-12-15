# AMD GCN3 / GFX8 (Polaris) ISA notes

## Target picks

| Property               | Value                                  |
| ---------------------- | -------------------------------------- |
| ISA family             | GCN Generation 3 (Volcanic Islands)    |
| LLVM `-mcpu`           | `gfx803` (Polaris10 / Ellesmere)       |
| PCI ID this aligns to  | `1002:67df` (matches `fsc-amd` shim)   |
| Wavefront size         | 64 (always; not configurable on GCN)   |
| SIMD shape             | 4 SIMD-16 lanes per CU, time-multiplex |
| Endianness             | little                                 |
| Object/Code container  | ELF64 (`elf64-amdgpu`), `e_machine=224`|

## Primary references

- AMD GCN3 ISA Reference Guide (revision 1.1), the public PDF currently mirrored
  at `https://www.amd.com/.../gcn3-instruction-set-architecture.pdf`. This is
  the canonical source.
- ROCm blog "Reading AMD GPU ISA" — useful prose intro to scalar/vector split,
  EXEC mask, and the memory class taxonomy.
- LLVM `lib/Target/AMDGPU/` — the most accurate machine-readable encoder.
  Specifically `SIInstrFormats.td`, `VOPInstructions.td`, `SOPInstructions.td`,
  `FLATInstructions.td`. When the PDF and LLVM disagree, LLVM is right.

## Register files

| File   | Count        | Width      | Notes                                          |
| ------ | ------------ | ---------- | ---------------------------------------------- |
| SGPR   | 102 user     | 32 bit     | + ~6 reserved. Pairs form 64-bit values.       |
| VGPR   | 256 per lane | 32 bit     | Per-lane; the file is 64 lanes wide.           |
| SCC    | 1 bit        | -          | Scalar condition code, set by most s_* ops.    |
| EXEC   | 64 bit       | -          | Lane mask: 1 = active, 0 = predicated off.     |
| VCC    | 64 bit       | -          | Vector compare carry. Also a SGPR pair s[106:107]. |
| M0     | 32 bit       | -          | Auxiliary for LDS, msg, indirect addressing.   |
| PC     | 48 bit       | -          | Program counter (per-wavefront).               |

Note: VCC and EXEC are aliased as SGPRs; instructions can reference them by
SGPR number (`EXEC_LO = 126`, `VCC_LO = 106` in GCN3) which the emulator must
honour.

## Instruction word shape

GCN3 instructions are 32-bit or 64-bit, identified by their high bits:

| Class | High bits           | Sizes  | Purpose                                  |
| ----- | ------------------- | ------ | ---------------------------------------- |
| SOP2  | `10` (bits 31..30)  | 32+32* | Scalar 2-operand ALU                     |
| SOPK  | `1011` (31..28)     | 32+32* | Scalar with 16-bit immediate             |
| SOP1  | `101111101` (31..23)| 32+32* | Scalar 1-operand ALU                     |
| SOPC  | `101111110` (31..23)| 32+32* | Scalar compare → SCC                     |
| SOPP  | `101111111` (31..23)| 32     | Scalar program-flow (branch, waitcnt…)   |
| SMEM  | `110000` (31..26)   | 64     | Scalar memory (constant cache)           |
| VOP2  | `0` (31)            | 32+32* | Vector 2-operand ALU                     |
| VOP1  | `0111111` (31..25)  | 32+32* | Vector 1-operand ALU                     |
| VOPC  | `0111110` (31..25)  | 32+32* | Vector compare → VCC                     |
| VOP3a | `110100` (31..26)   | 64     | 3-operand vector ALU with modifiers      |
| VOP3b | `110100` (31..26)   | 64     | 3-operand with sdst (e.g. v_add_u32)     |
| VINTRP| `110010` (31..26)   | 32     | Interpolation (pixel shader)             |
| DS    | `110110` (31..26)   | 64     | Local data share (LDS / GDS)             |
| MUBUF | `111000` (31..26)   | 64     | Untyped buffer load/store                |
| MTBUF | `111010` (31..26)   | 64     | Typed buffer load/store                  |
| MIMG  | `111100` (31..26)   | 64     | Image (texture) load/store/sample        |
| EXP   | `111110` (31..26)   | 64     | Export (PS/VS output)                    |
| FLAT  | `110111` (31..26)   | 64     | Flat address-space memory                |

`*` means: when the encoded source is the special `LITERAL` selector (255 for
most fields), a 32-bit immediate is appended, making the instruction 64 bits
total.

## Source/dest field encodings (the part the disassembler must get right)

The "SSRC" / "SDST" / "VSRC" / "VDST" fields are 7, 8, or 9 bits depending on
encoding. The common 9-bit `SSRC` encoding:

- `0..101`   → SGPR0 … SGPR101
- `102..103` → FLAT_SCR_LO/HI
- `104..105` → XNACK_MASK_LO/HI (GCN3+)
- `106..107` → VCC_LO/HI
- `108..123` → TTMP0..15
- `124`      → M0
- `125`      → reserved
- `126..127` → EXEC_LO/HI
- `128..208` → inline-constant integers (0..64 then -1..-16, then float consts)
- `240..247` → inline-constant floats 0.5, -0.5, 1.0, -1.0, 2.0, -2.0, 4.0, -4.0
- `251..254` → various special
- `255`      → LITERAL (next 32 bits are the immediate)
- `256..511` → VGPR0..VGPR255 (only valid in V-side encodings)

For `VSRC0/1` the field is 8 bits with no SGPR access; for `VSRC2` in VOP3 it
is also 9 bits and follows the same map.

## Observed canonical encodings (from our `tests/vadd_gfx803.dis`)

This is the LLVM 20-emitted vector-add. Decoding it by hand validates the
table above.

```
s_load_dwordx4   s[0:3], s[8:9], 0x0           C00A0004 00000000
s_load_dwordx2   s[4:5], s[8:9], 0x10          C0060104 00000010
v_lshlrev_b32_e32 v4, 2, v0                    24080082
s_waitcnt        lgkmcnt(0)                    BF8C007F
v_mov_b32_e32    v1, s1                        7E020201
v_add_u32_e32    v0, vcc, s0, v4               32000800
v_addc_u32_e32   v1, vcc, 0, v1, vcc           38020280
v_mov_b32_e32    v3, s3                        7E060203
v_add_u32_e32    v2, vcc, s2, v4               32040802
v_addc_u32_e32   v3, vcc, 0, v3, vcc           38060680
flat_load_dword  v5, v[0:1]                    DC500000 05000000
flat_load_dword  v2, v[2:3]                    DC500000 02000002
v_mov_b32_e32    v1, s5                        7E020205
v_add_u32_e32    v0, vcc, s4, v4               32000804
v_addc_u32_e32   v1, vcc, 0, v1, vcc           38020280
s_waitcnt        vmcnt(0)                      BF8C0F70
v_add_u32_e32    v2, vcc, v5, v2               32040505
flat_store_dword v[0:1], v2                    DC700000 00000200
s_endpgm                                       BF810000
```

Highlights:

- `0xBF8C0F70` is `s_waitcnt`: SOPP, op=0xC, `simm16 = 0x0F70`. The `simm16`
  field packs `vmcnt[3:0]`, `expcnt[2:0]`, `lgkmcnt[3:0]`. We need this in
  the emulator so cross-class memory ordering is correct.
- `0x32000800` is `v_add_u32_e32 v0, vcc, s0, v4`: high bit 0 = VOP2, op=0x19
  (encoded in bits 30..25), `VDST=v0`, `VSRC1=v4`, `SSRC0=s0`. VOP2 form of
  `v_add_u32` implicitly writes carry to VCC; the explicit `vcc` in the
  mnemonic is documentation, not an extra field.
- `0xDC500000 05000000` is FLAT with `op=0x14` (load_dword), addressing pair
  in VSRC, vdst in the second dword.

## Gotcha: gfx-version-specific VOP2 opcode numbers

Several common VOP2 ops were renumbered across GCN generations. We hit this
first time through: `v_lshlrev_b32` is `0x12` on gfx8/9 but `0x14` on gfx10+,
`v_add_u32` is `0x19` on gfx8 but `0x32` on gfx9. The decoder must be keyed
on the target generation. Authoritative source: LLVM
`lib/Target/AMDGPU/VOP2Instructions.td` (look at the `VOP2_Pseudo` defs and
their `let SubtargetPredicate = ...` lines).

For this project, `gfx803` (Polaris) opcodes are the canonical set; any
later-gen variant we add should be table-driven, not a one-off.

## What we actually need for the first emulator slice

To execute the vector-add wavefront in software we must implement:

- SOP1: `s_mov_b32`, `s_mov_b64` (kernel preamble in larger kernels).
- SOP2: scalar arithmetic where the compiler decides to use it.
- SOPK: not needed yet but cheap; `s_movk_i32` likely shows up soon.
- SOPP: `s_endpgm`, `s_waitcnt`, `s_branch`, `s_cbranch_*` — branches matter
  as soon as we add control flow.
- SMEM: `s_load_dword{,x2,x4,x8,x16}` — needed to read kernargs.
- VOP1: `v_mov_b32`.
- VOP2: `v_add_u32`, `v_addc_u32`, `v_sub_u32`, `v_subb_u32`,
  `v_lshlrev_b32`, `v_lshrrev_b32`, `v_ashrrev_i32`, `v_mul_lo_u32`,
  `v_and_b32`, `v_or_b32`, `v_xor_b32`, `v_cndmask_b32`.
- VOP3a / VOP3b for 3-operand forms of the above (with `_e64` mnemonics).
- FLAT: `flat_load_dword{,x2,x4}`, `flat_store_dword{,x2,x4}`.

That keeps the emulator under 1000 lines while running real LLVM-compiled
kernels. Everything else (MUBUF / MTBUF / MIMG / DS / EXP / VINTRP) can wait.

## Wavefront execution semantics

- EXEC mask gates writes for all vector ops. Reads happen on all lanes; only
  active lanes commit.
- VOPC writes VCC (or an SGPR pair in VOP3 form), one bit per active lane.
- Compare-and-branch: VOPC → SOPC test on EXEC/VCC → SOPP branch.
- Divergent control flow is handled by saving/restoring EXEC around the
  branch. The IF/ELSE/ENDIF idiom in LLVM AMDGPU lowers to explicit EXEC
  manipulation with `s_andn2_b64`, `s_or_saveexec_b64`, etc.
- `s_waitcnt` enforces ordering against three outstanding-op counters:
  vmcnt (VMEM / FLAT-VMEM), expcnt (exports), lgkmcnt (LDS / GDS / SMEM /
  FLAT-LDS). The emulator can model these as zero-latency (every memory op
  is "immediately complete") for first slice.

## Kernel ABI (amdhsa, code object v5)

Implicit inputs at entry (from `.amdhsa_*` directives in our test ASM):

- `s[0:3]` private segment buffer (descriptor for scratch)
- `s[4:5]` dispatch packet pointer
- `s[6:7]` queue pointer
- `s[8:9]` kernarg segment pointer  ← this is what the kernel actually uses
- `s[10:11]` dispatch ID
- `s[12]` workgroup_id.x
- `s[13]` workgroup_id.y
- `s[14]` workgroup_id.z
- `v0` workitem_id.x (and v1, v2 if enabled)
- `vcc`, `flat_scratch` reserved as the `.amdhsa_*` flags say

The `.amdhsa_user_sgpr_kernarg_segment_ptr 1` flag tells the runtime to put
the kernarg pointer in the next pair of user SGPRs. Our test kernel uses
`s[8:9]` because earlier user-SGPR slots are consumed by private seg buffer,
dispatch ptr, and queue ptr (all 1 in our LLVM output).

The emulator entry contract is therefore:
- Pre-load `s[0..15]` with the implicit values.
- Pre-load `v0` with the lane's `workitem_id.x` (and use EXEC=all-ones for
  the first slice; group size = wavefront size = 64).
- Set `PC = 0`, run until `s_endpgm`.

## Where this lives in the project

- `src/AmdGcn3.fs` will grow:
  - `decode : uint32 [] -> Instr` driven by the table above.
  - `encode : Instr -> uint32 []` (inverse, used by the emitter).
- `src/AmdEmu.fs` will own the wavefront state machine and a flat-memory model.
- `tests/vadd_gfx803.{ll,s,o,dis}` is the first round-trip oracle.
