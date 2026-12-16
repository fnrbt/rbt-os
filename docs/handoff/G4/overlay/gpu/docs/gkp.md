# GKP: Gen12 compiled-kernel package (version 1)

A GKP file holds a compute kernel compiled for Intel Gfx12.0 / Xe-LP
(8086:4680, Alder Lake-S GT1 and its siblings). It contains the Gen12 ISA
and everything a driver needs to dispatch it with GPGPU_WALKER. A driver
does not need ../gpu at runtime.

Code:
- Writer and reader: `src/Intel/Gen12Package.fs`, in the NativeAOT-safe
  Gpu.Intel library.
- Packaging from the IR backend: `IntelBackend.toPackage`.
- CLI: `Gpu pack <dir> [--all]`.

`Gpu pack` writes the following files:

| File | Contents |
|---|---|
| `<name>.gkp` | The integer sample packages (below). |
| `gkp_format.fs` | F# `[<Literal>]` byte offsets and constants. All are ints, so fsc's 64-bit-int subset can use them with 32-bit reads. |
| `gkp_format.h` | The same constants as C macros: `GKP_H_*` are header dword indices, and `GKP_B_*` / `GKP_C_*` are dword indices within a binding / CURBE entry. |
| `GkpSamples.fs` | The samples as `int64[]` of little-endian dwords. All values are non-negative, so fsc's sign extension of hex literals of 0x80000000 and above is not an issue. |
| `gkp_samples.h` | The samples as C `uint32_t` arrays. |
| `MANIFEST.txt` | For each sample: the CPU reference, bindings, CURBE, the IDD template and the walker fields. |
| `all/*.gkp` | With `--all`, every backend test kernel at every SIMD width. |

Every emulator test in `IntelBackendTests` dispatches its kernel only from
the package, after a write/read round trip. `gen12_gkp_format` also checks
three things:
- the round trip is exact;
- corruption is rejected;
- the IDD template decodes, as the fake GPU's walker decodes it, to the
  package's values.

## Encoding

- All fields are little-endian u32.
- Offsets are in bytes from the start of the package.
- The ISA offset is 64-byte aligned, because Kernel Start Pointer is
  [31:6]. The ISA length is a multiple of 16 bytes (uncompacted
  instructions).
- The ISA ends with an EOT send followed by 4 NOPs, so instruction
  prefetch past the EOT reads defined code.
- The package is laid out in this order: header (128 bytes), binding
  entries, CURBE entries, IDD template (32 bytes), name, zero padding to
  64, ISA.
- A reader must check:
  - magic, version and TOTAL_BYTES;
  - the checksum (FNV-1a 32 over the whole package with the CHECKSUM
    dword set to 0);
  - every offset and length is in range.

### Header (32 dwords)

| dw | name | meaning |
|---:|---|---|
| 0 | MAGIC | 0x31504B47 ("GKP1") |
| 1 | VERSION | 1 |
| 2 | HEADER_BYTES | 128 |
| 3 | TOTAL_BYTES | package size |
| 4 | DEVICE_ID | 0x4680 (any Gfx12.0 runs it) |
| 5 | GFX_VERSION | 1200 |
| 6 | SIMD | 8, 16 or 32 |
| 7 | GRF_COUNT | 128 |
| 8..10 | LOCAL_X/Y/Z | thread-group size |
| 11 | THREADS_PER_GROUP | ceil(X·Y·Z / SIMD) |
| 12 | SLM_BYTES | SLM per group, allocation-rounded (0, or 1K..64K, a power of two) |
| 13 | SCRATCH_BYTES | scratch per thread, allocation-rounded (0, or 1K << n) |
| 14 | FLAGS | bit0 barrier, bit1 SLM, bit2 scratch, bit3 atomics, bit4 images |
| 15 | CROSS_THREAD_REGS | cross-thread CURBE GRFs |
| 16 | PER_THREAD_REGS | per-thread CURBE GRFs |
| 17, 18 | ISA_OFFSET, ISA_BYTES | |
| 19, 20 | BINDING_OFFSET, BINDING_COUNT | 32-byte entries |
| 21, 22 | CURBE_OFFSET, CURBE_COUNT | 16-byte entries |
| 23 | IDD_OFFSET | INTERFACE_DESCRIPTOR_DATA template, 8 dwords |
| 24, 25 | NAME_OFFSET, NAME_BYTES | UTF-8, no NUL |
| 26 | WALKER_SIMD | GPGPU_WALKER dw4[31:30]: 0 SIMD8, 1 SIMD16, 2 SIMD32 |
| 27 | RIGHT_MASK | GPGPU_WALKER Right Execution Mask |
| 28 | VFE_SCRATCH_ENC | MEDIA_VFE_STATE dw1[3:0] (scratch = 1K << enc) |
| 29 | CHECKSUM | FNV-1a 32, computed with this dword = 0 |
| 30 | XEHP_DISPATCH | version 2 only: [2:0] COMPUTE_WALKER Emit Local, [5:3] Walk Order, [6] Emit Inline Parameter; 0 in version 1 |
| 31 | reserved | 0 |

### Binding entry (8 dwords)

| dw | field | meaning |
|---:|---|---|
| 0 | BTI | binding table index |
| 1 | KIND | 1 buffer, 2 image, 3 SLM, 4 scratch |
| 2 | IR_BINDING | the kernel's binding number (0xFFFFFFFF for SLM/scratch) |
| 3 | ELEM | 0 none, 1 u32, 2 i32, 3 f32 |
| 4 | COMPONENTS | elements per item (1..4) |
| 5 | FORMAT | buffer: 0x1FF (RAW). Image: the SURFACE_FORMAT the code expects (R32_FLOAT 0xD8, R32_SINT 0xD6, R32_UINT 0xD7; the RG/RGBA 32-bit variants for vectors) |
| 6 | ACCESS | 1 read, 2 write, 4 atomic |
| 7 | reserved | 0 |

How each kind is bound:
- **Buffers and images** need a RENDER_SURFACE_STATE at binding-table
  entry BTI.
  - Buffer surface: SURFTYPE_BUFFER (dw0[31:29] = 4), format RAW
    (dw0[26:18] = 0x1FF), with size − 1 split as
    dw2[6:0] / dw2[29:16] / dw3[31:21]. The address goes in dw8/dw9.
    Untyped messages work in bytes, so any size works. Accesses past the
    end read 0 and their writes are dropped.
  - Image surface: SURFTYPE_2D (1), dw0[26:18] = FORMAT, dw0[13:12] =
    tiling (0 linear, 3 Y-major), dw2 = (W−1) | (H−1)<<16,
    dw3 = pitch − 1, and the address in dw8/dw9. Coordinates are in
    pixels (x, y).
- **SLM** (BTI 254) and **scratch** (BTI 253, stateless) have no surface
  state. SLM comes from the IDD; scratch comes from MEDIA_VFE_STATE.

### CURBE entry (4 dwords)

| dw | field | meaning |
|---:|---|---|
| 0 | REGION | 0 cross-thread, 1 per-thread |
| 1 | OFFSET | byte offset within that region's block |
| 2 | KIND | 1 = ThreadIndex (u32: the thread's index in its group, 0..THREADS_PER_GROUP−1) |
| 3 | BYTES | 4 |

The MEDIA_CURBE_LOAD data is the cross-thread block
(CROSS_THREAD_REGS × 32 bytes), followed by one per-thread block
(PER_THREAD_REGS × 32 bytes) for each thread of the group, in thread order.
The total length is (CROSS + THREADS_PER_GROUP × PER) × 32 bytes. It is the
same for every group. Backend kernels today have CROSS = 0 and PER = 1,
with dword 0 = thread index. Kernels take no other arguments: a kernel's
inputs are its bindings.

### Thread payload (what the kernel reads)

- **r0** is the R0 header:
  - r0.1 = group ID X, r0.6 = group ID Y, r0.7 = group ID Z;
  - r0.2[30:24] = barrier ID;
  - r0.3[3:0] = per-thread scratch encoding;
  - r0.5[31:10] = this thread's scratch pointer (relative to General
    State Base).
- **r1 onward** is the cross-thread CURBE, then this thread's per-thread
  CURBE.
- Gfx12.0 generates no local IDs in hardware. The kernel derives them:
  lane = thread index × SIMD + channel, local x = lane mod X, and so on.
  This needs ThreadIndex in the CURBE.

### IDD template (8 dwords, INTERFACE_DESCRIPTOR_DATA)

Every field is final except two the loader patches:
- the Kernel Start Pointer (dw0[31:6], dw1[15:0]), which is the ISA's
  offset from Instruction Base Address;
- the Binding Table Pointer, ORed into dw4[15:5], which is relative to
  Surface State Base Address and 32-byte aligned.

| dw | contents |
|---:|---|
| 0, 1 | 0 (kernel start: loader) |
| 2 | 0 (IEEE float mode, no exceptions) |
| 3 | 0 (no samplers) |
| 4 | Binding Table Entry Count [4:0] (a prefetch hint: max buffer/image BTI + 1) |
| 5 | Constant URB Entry Read Length [31:16] = PER_THREAD_REGS; read offset 0 |
| 6 | Barrier Enable [21], Shared Local Memory Size [20:16] (0 none, n → 1K << (n−1)), rounding mode RTNE [23:22] = 0, Number of Threads in GPGPU Thread Group [9:0] |
| 7 | Cross-Thread Constant Data Read Length [7:0] = CROSS_THREAD_REGS |

A C reference loader is in `tools/intel/gkp_run.h`. It provides
`gkp_check` and `gkp_compute_run`, plus `t_compute_gkp` with CPU references
for the samples. It is written for the fake GPU's Linux gem test (i915
execbuffer helpers from its gemtest.c) and builds the batch below from the
package alone.

## Dispatch recipe

Command lengths: Gen12 `PIPE_CONTROL` is 6 dwords (header 0x7A000004, since
DWord Length is total − 2), and `STATE_BASE_ADDRESS` is 22 (0x61010014). A
command emitted short desynchronises the command streamer on real hardware
and on the model alike.

This is what the fake GPU model reads (fakegpu `Core/Compute.fs`, Mesa
genxml gen120 layouts). Real i915 + hardware accept the same batch.

1. `PIPELINE_SELECT` GPGPU (0x69040302 with mask bits). Then
   `PIPE_CONTROL` with CS stall, instruction-cache invalidate and state
   invalidate.
2. `STATE_BASE_ADDRESS`. The model latches General, Surface State,
   Dynamic State, Indirect Object and Instruction bases, plus Bindless
   Surface/Sampler (each only when its modify-enable bit 0 is set).
3. `MEDIA_VFE_STATE`. Only dw1/dw2 are read: dw1[3:0] = VFE_SCRATCH_ENC,
   and dw1[31:10] / dw2[15:0] = Scratch Space Base Pointer (relative to
   General State Base). Real hardware also needs Maximum Number of Threads,
   Number of URB Entries and URB/CURBE allocation sizes. Size the CURBE
   allocation for at least the CURBE length.
   - When FLAGS.scratch is set, allocate SCRATCH_BYTES × the hardware
     thread count. The scratch slot is FFTID: one slot per EU thread the
     GPU can run. On Xe-LP that is 96 EUs × 7 threads. The model uses the
     thread's index in the group.
4. `MEDIA_CURBE_LOAD`. dw2 = length in bytes; dw3 = data offset from
   Dynamic State Base.
5. `MEDIA_INTERFACE_DESCRIPTOR_LOAD`. dw2 = 32; dw3 = IDD offset from
   Dynamic State Base (64-byte aligned).
6. `GPGPU_WALKER`:
   - dw1 = IDD index 0, dw2 = 0 (no indirect data);
   - dw4 = WALKER_SIMD << 30 | (THREADS_PER_GROUP − 1) (thread width;
     height and depth 1);
   - dw5/dw7 = X start / X dimension (number of groups), dw8/dw10 = Y,
     dw11/dw12 = Z;
   - dw13 = RIGHT_MASK, dw14 = 0xFFFFFFFF.
7. `MEDIA_STATE_FLUSH`, then `PIPE_CONTROL` with CS stall and DC flush, so
   the results are visible to the CPU.

## Integer sample packages

These are SIMD16 kernels with local size 64×1×1: 4 EU threads per group
and per-thread CURBE dword 0 = thread index. Dispatch 4 groups (X
dimension 4), each binding a RAW buffer at BTI N of at least 1 KB.

| package | buffers | reference |
|---|---|---|
| `gkp_fill_i32` | b0 written | b0[i] = 3i + 7, i in 0..255 |
| `gkp_vadd_i32` | b0, b1 read; b2 written | b2[i] = b0[i] + b1[i] |
| `gkp_saxpy_i32` | b0 read; b1 read and written | b1[i] = 5·b0[i] + b1[i] |

Their IDD templates are 0 0 0 0 0x1/0x3/0x2 0x10000 0x4 0, and the walker
uses SIMD field 1, thread width 4 and right mask 0xFFFF.

## Version 2: Gfx12.5 (DG2)

A version 2 package is compiled for Gfx12.5 (DEVICE_ID 0x56A5, GFX_VERSION
1250; readers reject a VERSION/GFX_VERSION mismatch) and dispatched with
COMPUTE_WALKER, whose INTERFACE_DESCRIPTOR_DATA is inline:

- No CURBE: CURBE_COUNT = 0, PER_THREAD_REGS = 0, CROSS_THREAD_REGS = 0.
  The kernel takes its thread index from r0.2[7:0] and derives local IDs
  from it, so XEHP_DISPATCH has Emit Local 0 and Walk Order 0 (linear);
  bit 6 asks for Emit Inline Parameter (Mesa's payload layout, inline data
  may be zero).
- No scratch yet (SCRATCH_BYTES = 0; Gfx12.5 scratch would be a
  SURFTYPE_SCRATCH surface via CFE_STATE).
- Buffers are reached with LSC messages through the same binding table
  (BTI = binding index); SLM with flat LSC messages; images with HDC1 typed
  messages, as Mesa does on DG2.
- The IDD template is the Gfx12.5 layout: dw4 Binding Table Entry Count,
  dw5 threads [9:0], SLM size [20:16], Number Of Barriers [30:28] (1 with a
  barrier, as iris/anv set it); Thread Group Dispatch Size and Preferred SLM
  Allocation Size are left 0 for the driver.
- WALKER_SIMD and RIGHT_MASK map to COMPUTE_WALKER SIMD Size and Execution
  Mask.

## Versioning

VERSION changes when a field's meaning or position changes; readers must
reject other versions. New fields may be appended in the reserved dwords
or in new trailing tables within a version, but only if older readers can
ignore them.
