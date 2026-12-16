# GKA: gfx9 compiled-kernel package (version 1)

A GKA file holds one compute kernel compiled for AMD gfx9 (Vega: Raven /
Picasso `gfx902`, 1002:15dd / 15d8; Renoir / Cezanne `gfx90c`, 1002:1636 /
1638). It is the AMD sibling of GKP (`gkp.md`): everything a driver needs
to dispatch the kernel on a MEC compute queue (`SET_SH_REG` of the
`COMPUTE_*` registers, then `DISPATCH_DIRECT`). A driver does not need
gpu/ at runtime.

Code (track AG):
- Writer, reader, V# helper and emulator dispatch builder:
  `src/Amd/AmdPackage.fs` in the NativeAOT-safe Gpu.Amd library.
- IR -> gfx9 backend: `src/AmdGfx9Backend.fs`.
- Compositor packages: `scripts/gkagen` -> `os/gka_comp.fs`.

## Encoding

- Little-endian u32 fields; offsets in bytes from the package start.
- Layout: header (128 bytes), name (UTF-8, no NUL), zero padding to 256,
  ISA. The ISA offset is 256-byte aligned because `COMPUTE_PGM_LO` holds
  `address >> 8`; copy the ISA to a 256-byte aligned GPU address.
- The ISA region is padded with `s_endpgm` (at least 64 bytes past the
  code, to a 256-byte multiple) so instruction prefetch past the end
  reads defined code.
- A reader must check magic, version, TOTAL_BYTES, the checksum (FNV-1a 32
  over the package with the CHECKSUM dword = 0) and every offset/length.

### Header (32 dwords)

| dw | name | meaning |
|---:|---|---|
| 0 | MAGIC | 0x31414B47 ("GKA1") |
| 1 | VERSION | 1 |
| 2 | HEADER_BYTES | 128 |
| 3 | TOTAL_BYTES | package size |
| 4 | DEVICE_ID | 0x15DD (any gfx9 APU runs it) |
| 5 | GFX_VERSION | 902 |
| 6 | WAVE_SIZE | 64 |
| 7 | VGPR_COUNT | VGPRs used |
| 8..10 | LOCAL_X/Y/Z | workgroup size (`COMPUTE_NUM_THREAD_X/Y/Z`) |
| 11 | WAVES_PER_GROUP | ceil(X·Y·Z / 64) |
| 12 | LDS_BYTES | LDS per group (0 for the compositor kernels) |
| 13 | SCRATCH_BYTES | scratch per wave (0) |
| 14 | FLAGS | bit0 barrier, bit1 LDS, bit2 scratch |
| 15 | SGPR_COUNT | SGPRs incl. VCC/XNACK |
| 16 | USER_SGPRS | 2 (s[0:1] = kernarg VA) |
| 17, 18 | ISA_OFFSET, ISA_BYTES | padded ISA region |
| 19 | BINDING_COUNT | V#s in the kernarg block |
| 20 | KERNARG_BYTES | 16 · BINDING_COUNT |
| 21 | RSRC1 | `COMPUTE_PGM_RSRC1` value |
| 22 | RSRC2 | `COMPUTE_PGM_RSRC2` value (USER_SGPR, TGID_X/Y/Z_EN, TIDIG_COMP_CNT) |
| 23 | RSRC3 | 0 (gfx9 has none; reserved) |
| 24, 25 | NAME_OFFSET, NAME_BYTES | |
| 26 | CODE_BYTES | kernel code bytes (without padding) |
| 27, 28 | reserved | 0 |
| 29 | CHECKSUM | FNV-1a 32 with this dword = 0 |
| 30, 31 | reserved | 0 |

## Dispatch ABI

- `COMPUTE_USER_DATA_0/1` = kernarg VA (low, high). The kernel reads it in
  s[0:1].
- Kernarg block: binding b's buffer resource (V#, 16 bytes) at
  kernarg + 16·b. A raw-buffer V# is `{ base[31:0], base[47:32] (stride 0),
  size in bytes (NUM_RECORDS), 0x00027FAC }` (`AmdPackage.vsharp`).
  Out-of-range buffer reads return 0, out-of-range writes are dropped
  (Vega ISA §8.1.5 raw-buffer rule), so a V# bounds the kernel like an
  Intel RAW BTI.
- Workgroup ids: s2 = x, s3 = y (and z next) as enabled in RSRC2; thread
  ids: v0 = x, v1 = y, v2 = z per TIDIG_COMP_CNT.
- `DISPATCH_DIRECT` DIM_X/Y/Z = workgroup counts (as the walker on Intel).

The compositor kernels' parameter block and grid rules are identical to
the Intel ones (header of `os/gkp_comp.fs`): binding 4 is the 32-dword
params block, bindings 0..3 are surfaces S0..S3.
