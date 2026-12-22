# fakeamd: where the model's behaviour comes from

The model emulates an AMD Raven/Picasso APU (GC 9.1.0) at the interface
Linux amdgpu (v7.0) programs. Every behaviour below is derived from public
sources only:

- the amdgpu driver source;
- the register headers under `drivers/gpu/drm/amd/include`;
- atomfirmware.h;
- AMD's public PAL and ROCr packet builders.

No firmware is shipped and none is executed. PSP, SMU, RLC, CP/MEC, SDMA and
VCN firmware are high-level emulated (HLE) at their driver-visible
interfaces. The `vega` device in the Linux multi harness checks
initialization, IB tests and fence completion on first bind and again
after unbind/rebind, without a PCI reset or module reload. `AMD_REBIND=0`
runs only the first-bind checks. QEMU must support RAM-backed BARs
(`fakegpu_bar_ram_alias`); BAR0 accesses the carve-out independently of PCI
bus mastering.

## Navi 22 discovery-stage device

`navi22` is a separate discrete PCI function, not a Vega APU: 1002:73df,
gfx1031 ISA, GC IP 10.3.2, SDMA IP 5.2.2 and MP0/MP1 IP 11.0.11
(`amdgpu_ucode.c`). Linux maps GC 10.3.1 to the Van Gogh APU, despite the
similar ISA name. The Linux hardware matrix also lists Navi 22 VCN 3.0.0 and
DCN 3.0.0, unlike Raven's VCN 1.0 and DCN 1.0
(https://docs.kernel.org/gpu/amdgpu/amd-hardware-list-info.html).
AMD specifies 40 CUs and 12 GB for RX 6700 XT
(https://www.amd.com/en/products/graphics/desktops/radeon/6000-series/amd-radeon-rx-6700-xt.html);
other Navi 22 variants may be harvested differently, so these product figures
do not establish discovery register bases or per-array fuse masks.
The model uses a 12 GiB local-memory backing and a 256 MiB
BAR0 aperture through the QEMU LMEM ABI, with MM_INDEX/MM_INDEX_HI/MM_DATA
access to the same backing. It does not reserve guest system RAM. NBIO
`RCC_CONFIG_MEMSIZE` reports that size in MiB; the GFXHUB framebuffer
base, inclusive top and physical offset report its range in 16 MiB units
(`nbio_v2_3.c`, `gfxhub_v2_1.c`, and their register headers).

AMD's original [Navy Flounder support](https://github.com/torvalds/linux/commit/c8c959f601dcb64a4e152716099b727e3417ddaf)
explicitly selects [`sienna_cichlid_ip_offset.h`](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/amd/include/sienna_cichlid_ip_offset.h)
for this chip. The public UMR 1.0.5 `navy_flounder.asic` in the
[Fedora package](https://www.rpmfind.net/linux/RPM/epel/8/ppc64le/Packages/u/umr-1.0.5-1.el8.ppc64le.html)
independently selects `sienna_cichlid.soc15` and specifies the compatible
ATHUB 2.1.0, HDP 5.0.0, MMHUB 2.0.0, NBIO 2.3.0 and OSSSYS 5.0.0
register layouts. For GC, SDMA, MP0/MP1, DCN and VCN the model uses the
Navy Flounder versions from the Linux hardware matrix, not UMR's shared
register-definition versions. This is a driver-compatible discovery subset,
not a board capture: those layouts do not establish original discovery
revision bytes, fuse masks, UMC topology or other table contents. The model
lists VCN instance zero and does not infer additional active instances.

The separate `navi22` Linux multi hook has three independent checks. With the
build-service environment configured, run:
```
B_PINS='qemu native:fakeamd/Native nonative' NAVI22_STAGE=aperture tools/build/b run harness/multi/multi.sh --mode linux --require-all navi22
B_PINS='qemu native:fakeamd/Native nonative' NAVI22_STAGE=discovery KERNEL_APPEND=drm.debug=1 tools/build/b run harness/multi/multi.sh --mode linux --require-all navi22
B_PINS='qemu native:fakeamd/Native nonative' NAVI22_STAGE=bind tools/build/b run harness/multi/multi.sh --mode linux --require-all navi22
```
`aperture` checks PCI identity, the reported framebuffer range and
BAR0/indirect VRAM coherence, including an indirect access above 4 GiB.
It does not load amdgpu and will not overwrite VRAM once a driver owns it.
`discovery` checks that stock amdgpu decodes GC, MP0, MMHUB and DMU in the
model's v4 table at the top of VRAM minus 64 KiB and selects GMC, PSP and
Display Manager for this PCI function. Selection is not initialization.
The boot mailbox C2PMSG_33 is at dword 0x16061 (`amdgpu_discovery.c`),
offset 0x61 in MP0 segment zero (`mp_11_0_offset.h`); ready means the
table is in memory, not that PSP firmware or rings have initialized.
`bind` separately requires the driver symlink; it is expected to fail
without a Navi 22 VBIOS. There is no PSP ring, GPU page-table or DCN
engine implementation. The discrete PCI capability image is provisional,
not a hardware capture.

For the full register map, `NAVI22_DISCOVERY=/absolute/path/to/capture`
selects a trusted Linux `amdgpu_discovery` debugfs export for the card,
not a ROM or firmware image. On Linux this is under
`/sys/kernel/debug/dri/<card>/amdgpu_discovery`. Keep it outside the tree.
The model checks binary and IP checksums, die and record bounds, GC and
MP0 identity before exposing it in VRAM. This input supplies metadata, not
the missing IP implementations; `bind` still requires real driver binding.

The Linux firmware mappings for this profile include `navy_flounder_sos.bin`,
`navy_flounder_ta.bin`, `navy_flounder_smc.bin`, `navy_flounder_sdma.bin`,
`navy_flounder_vcn.bin`, and `navy_flounder_{ce,pfp,me,mec,mec2,rlc}.bin`
(`psp_v11_0.c`, `smu_v11_0.c`, `sdma_v5_2.c`, `gfx_v10_0.c`,
`amdgpu_ucode.c`). Actual requirements depend on enabled blocks and firmware
load path. These files must come from the host; none is shipped here.

Wave 1 adds Linux-v7.0-grounded register definitions and stubs in
`fakeamd/Core/Navi22.fs` (`Navi22Regs`) while preserving the cold default
3-arg `Navi22` contract used by `aperture`, `discovery` and `rom`:
- **GFXHUB v2.1** (`gc_10_3_0_offset.h`, `gc_10_3_0_sh_mask.h`, `gfxhub_v2_1.c`):
  `GCVM_L2_CNTL..5`, `GCVM_L2_STATUS` (idle 0), `GCVM_L2_PROTECTION_FAULT_*`
  (bit 0 of `CNTL` clears latched fault; `MORE_FAULTS` bit 0, `MAPPING_ERROR`
  bit 8, `RW` bit 18, `VMID` bit 20), `GCVM_CONTEXT0_CNTL`,
  `GCVM_CONTEXT0_PAGE_TABLE_{BASE,START,END}_ADDR_{LO,HI}32`,
  `GCMC_VM_{AGP_TOP,AGP_BOT,AGP_BASE}` (reset empty), `GCMC_VM_SYSTEM_APERTURE_*`,
  18 `GCVM_INVALIDATE_ENG0..17_{SEM,REQ,ACK,ADDR_RANGE_*}` with immediate
  `REQ -> ACK`, and `TranslateVmid0(mcAddr)` for flat 64-bit GART PTE lookup
  over `lmem`.
- **SDMA v5.2** (`gc_10_3_0_offset.h`, `sdma_v5_2.c`): instance 0/1 register
  banks (`+0x600` stride in GC segment 0), halted and idle at reset
  (`F32_CNTL = 1`, `STATUS_REG = 1`), plus GC segment 1
  `SDMA{0,1}_UCODE_{ADDR,DATA}` (`0x5880`/`0x58A0`) tracking per-instance
  ucode loads. Packet execution is not implemented.
- **PSP v11 / SMU v11 opt-in mailbox stubs** (`mp_11_0_offset.h`,
  `psp_v11_0.c`, `amdgpu_psp.h`, `psp_gfx_if.h`, `smu_v11_0.c`,
  `smu_v11_0.h`, `smu_v11_0_7_ppsmc.h`): enabled only through the 4-arg
  `Navi22(..., enableMailboxStubs = true)` constructor. The default cold
  device leaves `C2PMSG_81 = 0`. When enabled, PSP v11 models the bootloader
  `C2PMSG_35`/`36` handshake (`LOAD_SYSDRV`/`LOAD_KEY_DATABASE`/
  `LOAD_TOS_SPL_TABLE`/`LOAD_SOSDRV` advancing `C2PMSG_81` to 1 and
  `C2PMSG_64` to `0x80000000`), KM ring create/destroy (`0x20000`/`0x30000`)
  with `C2PMSG_69`/`70`/`71`, and `C2PMSG_67` wptr; SMU v11 handles
  `C2PMSG_66`/`82`/`90` with `SMU11_DRIVER_IF_VERSION_Navy_Flounder` (`0xE`)
  and `PPSMC_Result_UnknownCmd` (`0xFE`) for unknown commands. The returned
  SMU version (`0x00410000`) is a synthetic placeholder, not a firmware capture.

Wave 2 extends `fakeamd/Core/Navi22.fs` while keeping the default 3-arg
`Navi22` constructor cold (`C2PMSG_81 = 0`, BAR 2 doorbells rejected, no PSP
or SDMA execution) so `aperture`, `discovery` and `rom` remain unchanged:
- **Sparse/backed VRAM abstraction** (`INavi22Memory`, `SparseNavi22Memory`,
  `Navi22.AttachMemory`): wraps both QEMU's 12 GiB LMEM pointer (`AttachLmem`)
  and lazy 4 KiB page-backed sparse memory for deterministic unit testing
  without allocating 12 GiB. Indirect `MM_INDEX`/`MM_INDEX_HI`/`MM_DATA` reads
  and writes, discovery publication at VRAM top minus 64 KiB, and page-table
  walks share the same bounds-checked interface.
- **GFXHUB v2.1 multi-level walk** (`gc_10_3_0_sh_mask.h`, `gfxhub_v2_1.c`):
  `TranslateVmid0` decodes `GCVM_CONTEXT0_CNTL.PAGE_TABLE_DEPTH` (bits `[2:1]`)
  and `PAGE_TABLE_BLOCK_SIZE` (bits `[6:3]`). Depth 0 keeps flat 1-level GART;
  depths 1..3 walk `PDB(depth-1)..PDB0 -> PTB` (`depth = 3` is a 4-level
  48-bit walk with `ptbBits = 9 + blockSize`), honoring `AMDGPU_PDE_PTE`
  (bit 54) huge-page leaves at `PDB0`/`PDB1` (2 MiB / 1 GiB) and PDE base mask
  `0x0000FFFFFFFFFFC0`. Internal callers pass `write = true` on stores so
  `GCVM_L2_PROTECTION_FAULT_STATUS` sets `RW` (bit 18) alongside
  `MAPPING_ERROR` (bit 8) and the faulting GFN.
- **Opt-in PSP v11 GPCOM ring execution** (`psp_v11_0.c`, `psp_gfx_if.h`,
  `amdgpu_psp.c`): writing `MP0_C2PMSG_67` (dword wptr) drains 64-byte
  `struct psp_gfx_rb_frame` entries (`cmd_buf_addr_{lo,hi}` at `+0/+4`,
  `cmd_buf_size` at `+8`, `fence_addr_{lo,hi}` at `+12/+16`, `fence_value` at
  `+20`) with ring wrap-around. Requires a 64-byte-aligned ring `>= 64` bytes
  and `cmd_buf.buf_size >= 960`. Executes `GFX_CMD_ID_SETUP_TMR` (`5`),
  `GFX_CMD_ID_LOAD_IP_FW` (`6`), and `GFX_CMD_ID_DESTROY_TMR` (`7`) with
  command union at `+28` and writes the 96-byte `struct psp_gfx_resp` at
  `+864` before writing the completion fence. `LOAD_IP_FW` copies the image
  into the 4 KiB-aligned TMR bump allocator, returns `fw_addr_{lo,hi}`, and
  marks `SDMA0`/`SDMA1` (`GFX_FW_TYPE_SDMA0 = 9`, `GFX_FW_TYPE_SDMA1 = 10`)
  firmware loaded. Misaligned/undersized TMR returns `0xFFFF0003`, out-of-TMR
  or failed copy returns `0xFFFF0005`, and unsupported `cmd_id` returns
  `0xFFFF0002` with failure counts tracked. PSP ring/TMR accesses translate
  without latching GFXHUB faults (real PSP traverses MP0/MMHUB, not GFXHUB).
- **Opt-in SDMA v5.2 packet/doorbell engine** (`sdma_v5_2.c`,
  `navi10_sdma_pkt_open.h`): per-instance state for SDMA 0/1 with BAR 2
  64-bit doorbell routing (`SDMA0_GFX_DOORBELL` bit 28 enable and
  `SDMA0_GFX_DOORBELL_OFFSET` dword offset), `SDMA0_GFX_RB_CNTL` size/enable/
  `RPTR_WRITEBACK_ENABLE` (bit 12), `F32_CNTL` halt gate, firmware gate
  (direct `SDMA{0,1}_UCODE_DATA` or PSP `LOAD_IP_FW`), dynamic
  `SDMA0_STATUS_REG` bit 0 (`IDLE`), and `RPTR` byte writeback. All ring, IB,
  writeback and payload addresses are translated page-by-page through
  `Navi22.TranslateVmid0` (handling cross-page transfers over non-contiguous
  physical pages and latching GFXHUB faults with RW direction). Supports
  `NOP` (`0`), `COPY_LINEAR`/broadcast (`1/0`), `WRITE_LINEAR` (`2`),
  `INDIRECT` (`4`, with IB block/resume and VMID 0 enforcement), `FENCE` (`5`),
  `TRAP` (`6`, raising vector 0 when `SDMA0_CNTL.TRAP_ENABLE` is set),
  `POLL_REGMEM` (`8`, reusing `Cmp.test`, mem-poll safe for HDP-flush bit),
  and `CONST_FILL` (`11/0`). Non-zero `RB_VMID` / IB VMID are rejected rather
  than aliasing to VMID 0. Ring wrap-around and bounded execution loops are
  enforced; `PollSdma(inst)` resumes a blocked `POLL_REGMEM`.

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

The `vega-native` Linux test submits SDMA and GFX9 IBs through amdgpu on
the PCI function's render node. After two fence-ordered linear copies, it
blits a 17×4×2 subwindow between images with different row and slice
pitches, then copies the entire destination through GFX9 L2. A CPU check
covers the source, copied pixels and untouched padding. The packet fields
come from Linux's [SDMA4 header](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/amd/amdgpu/vega10_sdma_pkt_open.h)
and [soc15d.h](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/amd/amdgpu/soc15d.h).
AMD's [ROCr SDMA blitter](https://github.com/ROCm/ROCR-Runtime/blob/amd-staging/runtime/hsa-runtime/core/runtime/amd_blit_sdma.cpp)
shows the pre-GFX12 element sizes and minus-one pitch and extent encoding.
The model uses coherent memory for L2, not a cache timing simulation.
Subwindows with TMZ or byte swapping are not supported.

The native `vega-native` profile also enables `--scanout`, a firmware-posted
DCN1 HUBP0 and OTG0, not a simulated ATOM modeset or physical connector.
HUBP power, linear format, pitch, crossbar, viewport and flip registers follow
[Linux HUBP1](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/amd/display/dc/hubp/dcn10/dcn10_hubp.c)
and [the DCN1 headers](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/amd/include/asic_reg/dcn/dcn_1_0_offset.h).
The model latches address pairs on a 60 Hz virtual clock and hashes the visible
dwords fetched from UMA at a flip. It does not model link training or scanlines.
Linear primary surface addresses must be 256-byte aligned and fit inside VRAM
with pitch >= 4096 bytes (`1024 * 4`); invalid flips clear pending status bits,
leave the prior active scanout untouched and report `dcn_surface`.
The `opt/fsc/vega-display` diagnostic owns VRAM from 8 MiB through 12 MiB plus
five pages. It checks the latched frame and restores the posted primary before
the normal display driver adopts it. Do not enable this on an unreserved device.

Linux still skips DM. Its render node produces the same 1024×768 image with
1088 pixels per row as the OS. SDMA performs a dword `CONST_FILL`, then waits
for GFX9 `RELEASE_MEM` before blitting a 13×11 rectangle. Both guests verify
all pixels and padding; the visible image hash must also match the DCN fetch.
The fill size follows [ROCr](https://github.com/ROCm/ROCR-Runtime/blob/amd-staging/runtime/hsa-runtime/core/runtime/amd_blit_sdma.cpp);
`POLL_REGMEM` follows [sdma_v4_0.c](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/amd/amdgpu/sdma_v4_0.c).

The same test exchanges a 64-bit signal between GFX9 and SDMA4. It checks
a failed single-pass compare-and-swap, `COPY_DATA` of the old 32- and
64-bit values, addition across a dword boundary and a stalled graphics
submission. SDMA then adds −1 as in ROCr's `BuildAtomicDecrementCommand`.
Each queue must resume a looping compare-and-swap on the other's result.
Linux's [Vega TC_OP table](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/amd/include/vega10_enum.h)
defines the integer operations used by both packet formats. Engine
callbacks serialize these operations with other GPU packets, not with
concurrent guest CPU stores. The model polls at the same cadence as the
other packet waits rather than simulating the loop interval in GPU cycles.
Floating-point and encrypted atomics are not supported.

The control-flow submission follows PAL's [`While` and `EndWhile`](https://github.com/GPUOpen-Drivers/pal/blob/dev/src/core/hw/gfxip/gfxCmdStream.cpp).
The 14-dword `COND_INDIRECT_BUFFER` shares its opcode with the 4-dword
`INDIRECT_BUFFER`. The first descriptor selects the loop body, the second
the exit ([`PatchCondIndirectBuffer`](https://github.com/GPUOpen-Drivers/pal/blob/dev/src/core/hw/gfxip/gfx9/gfx9CmdStream.cpp)).
The body chains back in the submission's GPU address space. The guest
counts 69 iterations across bit 63, checks that a masked `WAIT_REG_MEM64`
stalls despite a matching low word, then signals the high word with SDMA
and checks that the exit ran only once. Packet layouts and comparison
codes follow PAL's [GFX9 builders](https://github.com/GPUOpen-Drivers/pal/blob/dev/src/core/hw/gfxip/gfx9/gfx9CmdUtil.cpp)
and [generated headers](https://github.com/GPUOpen-Drivers/pal/tree/dev/src/core/hw/gfxip/gfx9/chip).
Only ordinary memory-space waits are modeled for `WAIT_REG_MEM64`, not
register or preemptable operations. These 64-bit comparisons mask the
memory operand as described by [PAL](https://github.com/GPUOpen-Drivers/pal/blob/dev/inc/core/palCmdBuffer.h);
the guest uses references with zero bits outside the mask.

The three-engine Linux check submits a single SDMA4 `COPY_BROADCAST_LINEAR`
([Vega packet layout](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/amd/amdgpu/vega10_sdma_pkt_open.h))
to two differently offset destinations. It verifies both page-crossing
copies and the surrounding guards. Only plain, unswapped transfers are
modeled. GFX9 `SET_PREDICATION` samples the copied values with normal and
inverted polarity. Only the upper dword is nonzero, so Boolean32 and
Boolean64 must produce opposite results. The test requires ME firmware
feature 52 or newer, the [GFX9 PAL threshold for native Boolean32](https://github.com/GPUOpen-Drivers/pal/blob/a40241a1e6f5970a9313efe686a79c0a429ea5eb/src/core/hw/gfxip/gfx9/gfx9Device.cpp#L5376-L5381).
As in [PAL's universal queue](https://github.com/GPUOpen-Drivers/pal/blob/dev/src/core/hw/gfxip/gfx9/gfx9UniversalCmdBuffer.cpp#L9320-L9344),
predicated `WRITE_DATA` publishes the result. A compute-ring IB uses
[`COND_EXEC`](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/amd/amdgpu/gfx_v9_0.c#L5862-L5874)
to execute, skip, then execute adjacent writes. Linux `WAIT_CS` orders
these submissions; the test uses no shaders. Z-pass, primitive-count
predicates and accumulation across queries are not modeled.

KFD can submit to its high-priority queue immediately after committing the
KIQ mapping, without a wait between the doorbells
([`kgd_gfx_v9_hiq_mqd_load`](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/amd/amdgpu/amdgpu_amdkfd_gfx_v9.c)
and [`kq_submit_packet`](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/amd/amdkfd/kfd_kernel_queue.c)).
The CP keeps the posted write pointer until `MAP_QUEUES` claims its
doorbell. An unclaimed doorbell still triggers HWLINT when the KIQ drains.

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
- SDMA PTEPDE copy is untested by Linux so far. Beyond
  amdgpu's kernel paths, the Linux checks exercise COPY_DATA from the
  atomic return register to L2, ATOMIC_MEM and SDMA ATOMIC for integer
  add and compare-and-swap, and DMA_DATA memory-to-memory and L2-to-L2.
- Compute dispatch is not connected to a shader engine yet: DISPATCH_* raises
  HWLINT.
- SMN NBIF_MGCG_CTRL_LCLK and PCIE_CNTL2, and Raven MMHUB
  DAGB0_CNTL_MISC2, are stored with zero reset values; the clock-gating bits
  have no effect in the model.
