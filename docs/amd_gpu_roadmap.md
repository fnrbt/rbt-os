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

## Done (current state — 120/13 probe ioctls pass)

| Feature                              | Verified by                                           |
| ------------------------------------ | ----------------------------------------------------- |
| amdgpu driver init                   | `[drm] Initialized amdgpu 3.64.0`, `fb0: amdgpudrmfb` |
| AMDGPU_INFO surface (28 ioctls)      | `drm_amdgpu_probe` pass=120 fail=13                   |
| GEM/CTX/MMAP                         | round-trip mmap of dumb BO                            |
| `INDIRECT_BUFFER` IB read via VM PT  | walker resolves user VA → guest physical              |
| CS submission GFX / COMPUTE / SDMA   | fence signals, `CS_WAIT` status=completed             |
| **SDMA real memory copy** (64 B)     | bytes verified end-to-end                             |
| **SDMA stress copy (1 MB / 256 pg)** | every page's sentinel verified                        |
| DRM modeset on `amdgpu_vkms`         | 1024x768 `SETCRTC`                                    |
| kfd init (PCIe atomic-op cap)        | `/dev/kfd` opens, GET_VERSION=1.18                    |
| KFD basic ioctls                     | GET_VERSION, GET_PROCESS_APERTURES, GET_CLOCK_COUNTERS|
| KFD compute primitives               | ACQUIRE_VM, ALLOC_MEMORY_OF_GPU, FREE_MEMORY_OF_GPU   |
| MSI-X capability                     | Linux uses MSI-X vector 0 for IH delivery             |
| Larger VRAM (16 → 512 MB)            | CS + SDMA-copy verified at every size                 |
| SMU `start_smu` non-protection mode  | no longer hangs (mailbox returns OK)                  |
| **SET_SH_REG + DISPATCH_DIRECT**     | backend decodes packets, reads shader via VM walker   |
| **Kernarg flow (USER_DATA)**         | dump captures user_data[0] = kernarg VA               |
| **Dispatch-dump hand-off format**    | per-dispatch .bin (shader bytes) + .json (params)     |
| /tmp path isolation                  | parallel worktrees don't clobber                      |

## Next features, in priority order

Priority criteria:
1. Unlocks fundamentally new Linux behavior (e.g., compute dispatch)
2. Validates a clean ISA-execution-ready interface (DISPATCH_DIRECT)
3. Removes a structural limitation (PowerPlay/sensors, atomic ROM)
4. Improves comparability with real hardware behavior

### P0 — Compute dispatch path (foundation for GPU ISA work)  ✅ DONE

`PACKET3_SET_SH_REG` and `PACKET3_DISPATCH_DIRECT` both decoded;
backend reads shader bytes via VM walker; per-dispatch dump (`.bin` +
`.json`) gives `../gpu`'s ISA emulator a self-contained input. Kernarg
flow verified: `user_data[0:1]` correctly carries the kernarg VA.

### P1 — kfd compute primitive  ✅ MOSTLY DONE

Done: ACQUIRE_VM, ALLOC/FREE_MEMORY_OF_GPU, GET_CLOCK_COUNTERS. Still
TODO: AMDKFD_IOC_CREATE_QUEUE (user-mode compute queue), needed for
real ROCm dispatch.

### P2 — Real fence completion via IRQ  ✅ VERIFIED

CS_WAIT signals correctly for GFX/COMPUTE/SDMA. Earlier "hang" was a
probe bug (passing duration where absolute deadline expected).

### P3 — Larger workloads stress test  ✅ DONE

1 MB SDMA copy across 256 4KB pages verified byte-for-byte. VM walker
+ DMA path holds up.

### Next — AMDKFD_IOC_CREATE_QUEUE

Lets userspace map a doorbell + ring buffer for compute submissions
that bypass the amdgpu CS path entirely. ROCm's primary submission
mechanism. Backend would treat this like the existing KIQ→MEC HQD
mapping.

### Next — Kernarg buffer dump

The dispatch dump already records `user_data[0:1]` (kernarg VA); for
an ISA emulator to actually *execute* the load, it also needs the
kernarg buffer contents. Trivial extension: when user_data[0:1] looks
like a valid GPU VA, also dump the page at that VA into the dispatch
dump dir.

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
