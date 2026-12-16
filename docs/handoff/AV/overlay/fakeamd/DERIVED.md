# fakeamd: where the model's behaviour comes from

The model emulates an AMD Raven/Picasso APU (GC 9.1.0) at the interface
Linux amdgpu (v7.0) programs. Every behaviour below is derived from public
sources only:

- the amdgpu driver source;
- the register headers under `drivers/gpu/drm/amd/include`;
- atomfirmware.h.

No firmware is shipped and none is executed. PSP, SMU, RLC, CP/MEC, SDMA and
VCN firmware are high-level emulated (HLE) at their driver-visible
interfaces. amdgpu acceptance is the authority on what is correct: the
multi/vega Linux run, judged by harness/amd_verdict.py.

## Sources per block

| Block | Source (Linux v7.0) |
|---|---|
| Register map | `regs/gen_regs.py` over `asic_reg/*` (gc_9_0, mmhub_1_0, sdma0_4_1 (+PHASE2 from 4_0), vcn_1_0, mp_10_0, nbio_7_0, ...) with the vega10_ip_offset.h segment bases |
| VBIOS / VFCT | atomfirmware.h, amdgpu_bios.c, amdgpu_atomfirmware.c; no display object table (amdgpu: "No object header, skipping DM") |
| NBIO | nbio_v7_0.c, soc15.c (doorbell ranges, HDP flush, indirect access, strap/rev id) |
| GMC/GART/VM | gmc_v9_0.c, gfxhub_v1_0.c, mmhub_v1_0.c (FB/AGP/system aperture, flat VMID0 GART, 4-level walk, invalidation engines, MMHUB semaphore) |
| IH | vega10_ih.c (ring 0, wptr writeback, rptr doorbell, 32-byte IVs) |
| PSP 10 | psp_v10_0.c, amdgpu_psp.c, psp_gfx_if.h (C2PMSG ring, GPCOM frames, command responses, TMR copy, TA invoke) |
| SMU 10 | smu10_smumgr.c, smu10_hwmgr.c, rv_ppsmc.h, smu10_driver_if.h |
| GFX 9 CP/KIQ/MEC | gfx_v9_0.c, soc15d.h, v9_structs.h (PM4 subset, HQD banking, MQD load on MAP_QUEUES, EOP IVs) |
| SDMA 4.1 | sdma_v4_0.c, vega10_sdma_pkt_open.h |
| VCN 1.0 / JPEG | vcn_v1_0.c, jpeg_v1_0.c, amdgpu_vcn.[ch] |

## Unverified (Linux cannot observe it, or does not yet)

- WAIT_REG_MEM / POLL_REGMEM mask the reference value as well as the register.
  This is inferred from the KIQ write-then-wait VM flush passing the whole
  invalidate request as the reference.
- The PSP copies firmware into the TMR, but nothing executes it. Engines only
  check that their firmware was loaded.
- SMU clock values (DpmClocks), the 45 degC temperature and the SMU version
  numbers are plausible values, not measured ones.
- The VCN decode/encode/JPEG engines accept session messages without
  decoding or encoding anything. Producing real H.264 is a later milestone.
- COND_EXEC, DMA_DATA, COPY_DATA source and destination selects beyond those
  amdgpu's kernel paths use, and SDMA PTEPDE copy are untested by Linux so far.
- Compute dispatch is not connected to a shader engine yet: DISPATCH_* raises
  HWLINT.
- Reset values the public default headers lack: SMN NBIF_MGCG_CTRL_LCLK and
  PCIE_CNTL2 (both 0), and Raven MMHUB DAGB0_CNTL_MISC2 at 0x8f (0). These
  are stored only; nothing acts on the clock-gating bits.
- UNMAP_QUEUES RESET_QUEUES resets the HQD so that its PQ read and write
  pointers read 0. This is inferred from amdgpu's mqd_init, which reads
  CP_HQD_PQ_RPTR for a freshly initialised queue. The unbind/rebind cycle
  exercises it.
