# Dispatch dump format

When `fake_gpu_vfio_user.py` is run with `--amdgpu-dispatch-dump-dir DIR`
(or the wrapper env `AMDGPU_DISPATCH_DUMP_DIR=DIR`), every PM4
`DISPATCH_DIRECT` packet observed on a compute ring writes a triplet of
files under `DIR`:

```
dispatch_NNNN.json          metadata (always)
dispatch_NNNN.bin           raw shader bytes (always)
dispatch_NNNN.kernarg.bin   bytes at user_data[0:1] VA (optional)
```

`NNNN` is a monotonically increasing zero-padded counter starting at
`0000`. The counter is per-backend-process; restarts reset it.

The format is meant to be a self-contained input for any consumer that
wants to *execute* the dispatch in software. `../gpu/Gpu.AmdEmu` is the
reference consumer; `tools/inspect_dispatch.py` in this repo is a
trivial reader/printer that double-checks the format.

## JSON schema

`dispatch_NNNN.json` is a single object with fixed keys:

| field                | type     | description                                                          |
| -------------------- | -------- | -------------------------------------------------------------------- |
| `format`             | int      | Schema version. Currently `1`.                                       |
| `ring`               | str      | Backend label, e.g. `"comp0"`..`"comp7"`, `"gfx"`. Source ring.      |
| `vmid`               | int      | VMID the IB was running under when the dispatch packet executed.    |
| `isa`                | str      | ISA name. Always `"amdgcn-gfx803"` for the Polaris emulation here.  |
| `shader_va`          | int      | GPU virtual address of the shader entry point (post-256-byte align).|
| `shader_size`        | int      | Number of bytes captured in `dispatch_NNNN.bin`. Default 64; tunable.|
| `grid_x` / `_y`/`_z` | int      | Workgroup count along each dim (from the DISPATCH_DIRECT packet).   |
| `threadgroup_x`..`_z`| int      | Threads per workgroup (from COMPUTE_NUM_THREAD_X/Y/Z registers).    |
| `compute_pgm_rsrc1`  | int      | Raw 32-bit COMPUTE_PGM_RSRC1 register value (VGPR/SGPR/etc. counts).|
| `compute_pgm_rsrc2`  | int      | Raw 32-bit COMPUTE_PGM_RSRC2 register value (USER_SGPR/TGID/etc.).  |
| `user_data`          | int\[16] | COMPUTE_USER_DATA_0..15 SGPR contents at dispatch time.             |
| `kernarg_va`         | int?     | `null` if no kernarg buffer was dumped, otherwise the VA.           |
| `kernarg_size`       | int      | Bytes captured in `dispatch_NNNN.kernarg.bin`. Currently always 4096.|
| `kernarg_bin`        | str?     | Basename of the kernarg dump file, or `null`.                       |
| `dispatch_initiator` | int?     | DISPATCH_INITIATOR value from the packet, or `null` if not present.  |

## `.bin` (shader bytes)

Raw amdgcn-gfx803 ISA bytes read out of guest memory at `shader_va` via
the backend's VM walker. Length is `shader_size` (default 64 bytes;
override via `--amdgpu-shader-peek-bytes` / `AMDGPU_SHADER_PEEK_BYTES`).
Little-endian as the GPU sees it; `llvm-objdump -d --mcpu=gfx803` will
decode this directly.

## `.kernarg.bin` (kernarg buffer)

Written only when `user_data[0:1]` packed as a 64-bit value looks like a
user-VM GPU VA (i.e., below the kernel GART aperture at
`0x000000FF00000000`). Contains 4096 bytes (one page) read at that VA
through the VM walker.

## When to expect each file

| Compute dispatch shape                 | `.bin` | `.kernarg.bin` | Notes                                                  |
| -------------------------------------- | ------ | -------------- | ------------------------------------------------------ |
| Trivial `s_endpgm` (no kernargs)        | yes    | no             | `user_data` all zero.                                  |
| Kernel reads kernargs via `s_load_*`    | yes    | yes            | `user_data[0:1]` carries the kernarg buffer VA.        |
| Kernel uses 3+ kernarg descriptors      | yes    | partial         | Only `user_data[0:1]` is followed. Extend if needed.   |

The current dump captures the *first* page at the kernarg VA. If a real
kernel layout uses kernargs of more than 4 KB this is conservative —
trivially extended by reading a configurable size in the backend.

## Worked example (matches `tools/inspect_dispatch.py` output)

```json
{
  "format": 1,
  "ring": "comp1",
  "vmid": 7,
  "isa": "amdgcn-gfx803",
  "shader_va": 2097152,
  "shader_size": 64,
  "grid_x": 1, "grid_y": 1, "grid_z": 1,
  "threadgroup_x": 1, "threadgroup_y": 1, "threadgroup_z": 1,
  "compute_pgm_rsrc1": 192,
  "compute_pgm_rsrc2": 146,
  "user_data": [2359296, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
  "kernarg_va": 2359296,
  "kernarg_size": 4096,
  "kernarg_bin": "dispatch_0001.kernarg.bin",
  "dispatch_initiator": null
}
```

Companion `.bin` first 12 bytes (little-endian):

```
00 24 00 c2   7f 00 8c bf   00 00 81 bf
^^^^^^^^^^^   ^^^^^^^^^^^   ^^^^^^^^^^^
s_load_dwordx2 s_waitcnt    s_endpgm
s[0:1], s[0:1] lgkmcnt(0)
```

Companion `.kernarg.bin` first 8 bytes:

```
ef be ad de be ba fe ca
^^^^^^^^^^^ ^^^^^^^^^^^
0xDEADBEEF  0xCAFEBABE   ← what `s_load_dwordx2` would load into s[0:1].
```

An ISA emulator (e.g. `../gpu`'s `Gpu.AmdEmu`) given these three files
has everything to simulate the dispatch and produce `s[0] = 0xDEADBEEF,
s[1] = 0xCAFEBABE` at `s_endpgm`.

## Relationship with `../gpu`

`../gpu` builds the AMD GCN3 emitter + emulator. It also has its own
vfio-user backend (`tools/qemu/fake_gpu/server.py`) that speaks a
*custom* PCI protocol (FSCP) — guest binaries directly write shader +
kernargs to BAR0 and trigger a doorbell. That path bypasses amdgpu
entirely; it's the right choice for ../gpu's "execute compiled shaders
end-to-end" goal because it removes a huge surface area.

This repo's backend (`scripts/fake_gpu_vfio_user.py`) sits in the
*other* lane: it makes Linux's real `amdgpu` driver bind and treat the
emulated device as a real Polaris GPU, then accepts PM4 IBs through the
full DRM/amdgpu CS path. The dispatch dump exists so this lane could
*also* feed a downstream emulator if someone wanted Linux-side compute
submission end-to-end. The two backends remain independent; they don't
import or call each other.
