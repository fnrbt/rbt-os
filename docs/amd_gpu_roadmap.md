# AMD GPU emulation roadmap (fsc-amd)

Tracks what's done, what's next, and the rough priority for the AMD
vfio-user shim and probe surface in this branch. Sibling repo `../gpu`
will eventually own *shader execution* via its own backend; this branch
remains the driver-side shim that Linux's `amdgpu` actually binds to.

## Architecture

```
+-------- QEMU guest (Linux 6.17) ------------+
|  amdgpu driver bound to vfio-user PCI dev   |
|  userspace: drm_amdgpu_probe.c (this repo)  |
|             tests AMDGPU_INFO/CS/etc.       |
|       ┌── vfio-user socket ──┐              |
+-------│---------------------│---------------+
        ▼                     ▲
+----- host fake_gpu_vfio_user.py (this repo) +
|  PCI config (vendor=1002, device=67df,      |
|              MSI-X cap, PCIe atomics cap)   |
|  BAR0 = VRAM aperture (256 MB default)      |
|  BAR2 = doorbells, BAR5 = MMIO regs         |
|  Polaris shim:                              |
|    * GMC / GART table walk                  |
|    * VM page-table walker (per-context)     |
|    * IH ring + EOP IRQ via MSI-X            |
|    * SDMA ring (gen_ptepde, copy_linear,    |
|        write_linear, indirect, fence, ...)  |
|    * GFX ring (PM4 NOP/WRITE_DATA/EOP/     |
|        RELEASE_MEM/SET_REG/INDIRECT_BUFFER) |
|    * KIQ + 8 compute rings                  |
|    * SMU mailbox stubs (boot polls + RESP)  |
+---------------------------------------------+
```

## Done (current state)

| Feature                              | Verified by                                           |
| ------------------------------------ | ----------------------------------------------------- |
| amdgpu driver init                   | `[drm] Initialized amdgpu 3.64.0`, `fb0: amdgpudrmfb` |
| AMDGPU_INFO surface (28 ioctls)      | `drm_amdgpu_probe` pass=79 fail=13                    |
| GEM/CTX/MMAP                         | round-trip mmap of dumb BO                            |
| `INDIRECT_BUFFER` IB read via VM PT  | walker resolves user VA → guest physical              |
| CS submission GFX / COMPUTE / SDMA   | fence signals, `CS_WAIT` status=completed             |
| **SDMA real memory copy**            | bytes verified end-to-end                             |
| DRM modeset on `amdgpu_vkms`         | 1024x768 `SETCRTC`                                    |
| kfd init (PCIe atomic-op cap)        | `/dev/kfd` opens, GET_VERSION=1.18                    |
| KFD ioctls (VERSION, APERTURES)      | both pass                                             |
| MSI-X capability                     | Linux uses MSI-X vector 0 for IH delivery             |
| Larger VRAM (16 → 512 MB)            | CS + SDMA-copy verified at every size                 |
| SMU `start_smu` non-protection mode  | no longer hangs (mailbox returns OK)                  |
| /tmp path isolation                  | parallel worktrees don't clobber                      |

## Next features, in priority order

Priority criteria:
1. Unlocks fundamentally new Linux behavior (e.g., compute dispatch)
2. Validates a clean ISA-execution-ready interface (DISPATCH_DIRECT)
3. Removes a structural limitation (PowerPlay/sensors, atomic ROM)
4. Improves comparability with real hardware behavior

### P0 — Compute dispatch path (foundation for GPU ISA work)

**Why:** This is the gateway to shader execution. `../gpu` plans to
intercept exactly these PM4 packets to read shader bytes and run them
through their emulator. Even though `../gpu` will write its own backend,
proving the path here first means we know exactly what packets must be
handled and how the kernel feeds them.

1. **`PACKET3_SET_SH_REG` decoding** — kernel writes COMPUTE_PGM_LO/HI
   (shader VA) and COMPUTE_PGM_RSRC1/RSRC2 (resource descriptors).
   Backend needs to recognize these and stash them in a "current dispatch
   state" per compute ring.
2. **`PACKET3_DISPATCH_DIRECT` packet** — kernel submits a workgroup
   launch. Backend extracts: shader VA, workgroup dims (X/Y/Z),
   thread-group size. Verify by reading the shader bytes through the
   VM walker — the bytes should be GCN3 ISA.
3. **Userspace compute submission probe** — extend `drm_amdgpu_probe.c`
   to build a tiny PM4 IB containing SET_SH_REG + DISPATCH_DIRECT, submit
   on a compute ring, observe what shader VA the kernel materializes.
   Even with a no-op shader (just `s_endpgm`), the path is exercised.

### P1 — kfd compute primitive

**Why:** kfd is the real ROCm-style compute path. We can already open
`/dev/kfd`; extending to actual queue creation would let ROCm-style code
run.

1. **`AMDKFD_IOC_CREATE_PROCESS`** — establishes a KFD process binding.
2. **`AMDKFD_IOC_ACQUIRE_VM`** — binds a DRM render-node fd as the
   process's VM source.
3. **`AMDKFD_IOC_ALLOC_MEMORY_OF_GPU`** — allocates GPU memory through
   KFD.
4. **`AMDKFD_IOC_CREATE_QUEUE`** (compute queue) — exposes a user-mode
   queue. Backend would treat this like a KIQ-mapped compute queue.
5. Extend probe to call each. Each one that returns rc=0 is one more
   ROCm-required ioctl proven reachable.

### P2 — Real fence completion via IRQ (currently works, but verify path)

**Why:** We confirmed CS_WAIT completes, but the wait timeout was a probe
bug (absolute vs relative). The IRQ path *did* fire correctly. Worth
documenting and adding a probe that *deliberately* slow-fences (e.g.,
submits a long IB) to validate the fence isn't being signaled by some
non-IRQ shortcut.

### P3 — Larger workloads stress test

**Why:** Currently we submit 4-NOP IBs and 64-byte SDMA copies. Real
applications submit IBs of 100s–1000s of dwords and SDMA copies of MBs.

1. SDMA copy of 1 MB src → dst BO. Verifies the VM walker holds up under
   load and the backend's `_amdgpu_gpu_read`/`_dma_read` path is correct
   for sizes that span multiple pages.
2. GFX IB with hundreds of NOPs + WRITE_DATA packets. Exercises PM4
   stream parser robustness.

### P4 — PowerPlay/SMU sensors (deep)

**Why:** 9 of 13 probe failures are `INFO_SENSOR` returning ENOENT
because PowerPlay is disabled. Enabling it would unlock realistic
sensor readings (sclk/mclk/temp/load).

Blockers:
1. ATOM ROM needs a PowerPlay (`Object_HeaderTable + GFX_Info` + PP
   table) section. Extend `make_amd_atom_rom.py`.
2. `Polaris10_SetupGfxLvlStruct` and `Polaris10_AVFSEventMgr` walk the
   SMU and copy DPM tables. Need to emulate SMU RAM reads for these.
3. Real sensor queries via `smu7_send_msg_to_smc_with_parameter` — the
   mailbox protocol works; just need the right message IDs.

### P5 — gfx9 / Vega chip variant

**Why:** Forces the shim to factor Polaris-specific tables/registers out
into a chip table. Mostly structural — would make the codebase friendlier
to extending to RDNA later.

### P6 — DC (Display Core) path

**Why:** Currently we use `dc=0` + `amdgpu_vkms` (virtual display). Real
display would require enabling DC, which involves the full display
controller pipeline (DCN). Significant project.

## Integration with `../gpu`

The roadmap above is for **this branch**. The `../gpu` project will
write its own vfio-user backend per its `docs/injection.md` — it will
not import code from here. The value of advancing this branch is:

1. We *prove* the PM4 SET_SH_REG + DISPATCH_DIRECT path is reachable from
   real Linux/amdgpu, which guides `../gpu`'s backend design.
2. The `drm_amdgpu_probe.c` userspace probe in this repo will work
   against either backend, providing a comparison oracle.
3. Once `../gpu`'s ISA emulator lands, we could optionally wire this
   backend to call out to it for shader execution — but that's a future
   choice; not committed.
