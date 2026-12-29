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

## Linux oracle (`run_oracle.sh`)

`run_oracle.sh` boots an unmodified Ubuntu kernel (default
`7.0.0-38-generic`) with its stock `amdgpu.ko` and firmware against
`Native/out/libfakeamd.so`. It needs only QEMU with `fsc-pci-model`, BusyBox
and gcc; run it on vst, where it takes `/tmp/vst-qemu.lock`:
```
CHIP=raven ./run_oracle.sh                         # also CHIP=picasso, MACHINE=q35
CHIP=picasso APPEND=pci=nomsi SMP=1 ./run_oracle.sh  # INTx
CHIP=navi22 STAGE=discovery ./run_oracle.sh        # aperture | discovery | rom
```
Raven and Picasso go through probe, unbind/bind, module reload,
`pm_test=devices` suspend, real S3 with an RTC wake, a hung GFX and a hung
compute job, and `amdgpu_gpu_recover`. After every step the guest runs
`amdgpu_test_ib`, `oracle_verdict.py` compares emitted and signalled fences for
every ring, and `cross_engine.c` submits SDMA, GFX and compute jobs. Any amdgpu
error, kernel splat or HWLINT finding fails the run; only the timeout and
queue-reset messages of the hang step itself are expected.

Behaviour the oracle established (Linux v7.0 sources in parentheses):
- `WRITE_DATA` with `DST_SEL = 8` on the gfx ring is preemption meta data,
  addressed in the job's VM. Linux emits the CE payload for every job
  (`gfx_v9_ring_emit_cntxcntl`) but maps the CSA only with MCBP or SR-IOV, so
  the model holds the payload and stores it only for an IB with `PRE_ENB`. That
  a real CP drops it otherwise is inferred from this, not from CP documentation.
- `CP_VMID_RESET` aborts the gfx IB of the requested VMIDs and skips their
  later IBs until the request is cleared (`gfx_v9_0_reset_kgq`).
- `PPSMC_MSG_DeviceDriverReset` (mode 2) resets the GFX and SDMA engines. Linux
  uses it on Picasso, not on the original Raven (`soc15_asic_reset`).

Not covered, because the model does not implement it or an input is missing:
Navi 22 beyond the VBIOS lookup (needs a board ATOM VBIOS, `NAVI22_VBIOS`, and
engines the default device does not have; `--navi22-engines` is covered by unit
tests only), shader execution, and display (the VBIOS has no display objects,
so Linux runs headless). PSP is covered only as the APU's PSP 10 mailbox/ring.
The AMD IOMMU is not modelled here; FCH has its own model in `models/fch`.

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
B_PINS='qemu native:models/amd/Native nonative' NAVI22_STAGE=aperture tools/build/b run harness/multi/multi.sh --mode linux --require-all navi22
B_PINS='qemu native:models/amd/Native nonative' NAVI22_STAGE=discovery KERNEL_APPEND=drm.debug=1 tools/build/b run harness/multi/multi.sh --mode linux --require-all navi22
B_PINS='qemu native:models/amd/Native nonative' NAVI22_STAGE=bind tools/build/b run harness/multi/multi.sh --mode linux --require-all navi22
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
`models/amd/Core/Navi22.fs` (`Navi22Regs`) while preserving the cold default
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

Wave 2 extends `models/amd/Core/Navi22.fs` while keeping the default 3-arg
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

Wave 3 extends `models/amd/Core/Navi22.fs` while keeping the default 3-arg
`Navi22` constructor cold (`C2PMSG_81 = 0`, BAR 2 doorbells rejected, no IH,
PSP, SDMA or GFX10 CP execution) so `aperture`, `discovery` and `rom` remain
unchanged:
- **OSSSYS v5.0.0 IH ring 0** (`osssys_5_0_0_offset.h`,
  `osssys_5_0_0_sh_mask.h`, `navi10_ih.c`, `soc15_ih_clientid.h`,
  `irqsrcs_sdma{0,1}_5_0.h`, `irqsrcs_vmc_1_0.h`, `irqsrcs_gfx_10_1.h`):
  registers in OSSSYS segment 0 (`0x10A0`): `IH_VMID_0_LUT` (`0x0000`, 16
  entries), `IH_VMID_0_LUT_MM` (`0x0010`, 16 entries), `IH_RB_CNTL` (`0x0080`),
  `IH_RB_BASE`/`HI` (`0x0081`/`0x0082`, `[39:8]`/`[47:40]`), `IH_RB_RPTR`
  (`0x0083`), `IH_RB_WPTR` (`0x0084`, `RB_OVERFLOW` bit 0, `OFFSET` mask
  `0x3FFFC`), `IH_RB_WPTR_ADDR_HI`/`LO` (`0x0085`/`0x0086`), `IH_DOORBELL_RPTR`
  (`0x0087`, `OFFSET` bits `[25:0]`, `ENABLE` bit 28), `IH_CNTL` (`0x00C0`),
  `IH_CNTL2` (`0x00C1`), and `IH_STATUS` (`0x00C2`). Following Linux
  `navi10_ih.c`, the GPU writes 32-byte SOC15 IVs to physical MC memory
  (VRAM or host DMA), DMA-writes `wptr | overflow` to `IH_RB_WPTR_ADDR_{LO,HI}`
  when `WPTR_WRITEBACK_ENABLE` (bit 8) is set, and raises vector 0. The driver
  returns `rptr` through the BAR 2 32-bit `IH_DOORBELL_RPTR` doorbell (4- or
  8-byte writes accepted) or MMIO `IH_RB_RPTR`; `RPTR_REARM` (bit 21) re-raises
  vector 0 if unread entries remain. Full-ring drops latch `RB_OVERFLOW` when
  `WPTR_OVERFLOW_ENABLE` (bit 16) is set and clear on `IH_RB_CNTL` bit 31
  (`WPTR_OVERFLOW_CLEAR`). SDMA v5.2 `TRAP` (`client 0x08/0x09`, `src 224`),
  GFXHUB v2.1 faults (`client 0x1B`, `src 0`, with VMID and `IH_VMID_n_LUT`
  PASID), and GFX10 CP EOP/bad-opcode interrupts (`client 0x14`, `src 181/183`)
  post IVs when IH is enabled, falling back to direct `RaiseVector 0` only when
  IH is disabled in active engine mode (cold 3-arg `Navi22` remains silent on
  faults). Timestamps use a deterministic monotonic counter rather than a real
  25 MHz wall clock.
- **VMID 1..15 multi-level page-table walks** (`gc_10_3_0_offset.h`,
  `gc_10_3_0_sh_mask.h`, `gfxhub_v2_1.c`): initializes all 16 contexts
  (`GCVM_CONTEXT0..15_CNTL` stride 1 dword from `0x15FC`;
  `PAGE_TABLE_{BASE,START,END}_ADDR_{LO,HI}32` stride 2 dwords from
  `0x1667`/`0x1687`/`0x16A7`) and honors `GCVM_CONTEXTS_DISABLE` (`0x160C`).
  `TranslateVmid(vmid, mcAddr, write)` and `TranslateVmid0(mcAddr)` share the
  same `walkPageTables` helper (flat depth 0 and multi-level depths 1..3 with
  `AMDGPU_PDE_PTE` bit 54 huge pages). Non-zero VMIDs never alias to physical
  VRAM identity or the AGP aperture; disabled/out-of-range/unmapped accesses
  latch GFXHUB faults with the faulting VMID in bits `[23:20]`. SDMA v5.2 now
  executes non-zero `RB_VMID` rings and non-zero IB VMIDs (retaining `ibVmid`
  across blocked `POLL_REGMEM` resumes); an unconfigured non-zero `RB_VMID`
  still fails cleanly via a real VMID translation fault instead of aliasing
  to VMID 0.
- **Minimal opt-in GC 10.3.2 GFX10 ring/CP stub** (`gc_10_3_0_offset.h`,
  `gc_10_3_0_sh_mask.h`, `gfx_v10_0.c`, `nvd.h`, `irqsrcs_gfx_10_1.h`):
  registers in GC segment 0 (`0x1260`): `GRBM_STATUS` (`0x0DA4`, idle 0),
  `GRBM_GFX_CNTL` (`0x0DC2`), `CP_STAT` (`0x0F40`, idle 0), `CP_MEC_CNTL`
  (`0x0F55`), `CP_ME_CNTL` (`0x0F56`, reset halted: bits `24|26|28`),
  `CP_RB0_RPTR` (`0x0F60`), `CP_RB_WPTR_DELAY` (`0x0F61`),
  `CP_RB_WPTR_POLL_CNTL` (`0x0F62`), `CP_RB0_BASE`/`HI` (`0x1DE0`/`0x1E51`,
  `addr >> 8` / `addr >> 40`), `CP_RB0_CNTL` (`0x1DE1`, `RB_BUFSZ` bits `[5:0]`,
  `RB_NO_UPDATE` bit 27), `CP_RB0_RPTR_ADDR`/`HI` (`0x1DE3`/`0x1DE4`),
  `CP_RB_VMID` (`0x1DF1`), `CP_RB0_WPTR`/`HI` (`0x1DF4`/`0x1DF5`, in dwords),
  `CP_RB_DOORBELL_RANGE_{LOWER,UPPER}` (`0x1DFA`/`0x1DFB`), `CP_INT_CNTL_RING0`
  (`0x1E0A`, `TIME_STAMP_INT_ENABLE` bit 26), `CP_RB_WPTR_POLL_ADDR_{LO,HI}`
  (`0x1E8B`/`0x1E8C`), `CP_RB_DOORBELL_CONTROL` (`0x1E8D`, `DOORBELL_OFFSET`
  bits `[27:2]`, `DOORBELL_EN` bit 30), and `CP_RB_ACTIVE` (`0x1F40`). Supports
  BAR 2 64-bit doorbell and MMIO `WPTR` kicks, `RPTR` writeback, ring wrap,
  type-2 NOPs, and PM4 type-3 `NOP` (`0x10`), `WRITE_DATA` (`0x37`, register
  and memory/L2), `RELEASE_MEM` (`0x49`, 32-bit/64-bit/timestamp write + EOP
  IV when `CP_INT_CNTL_RING0` bit 26 is set), `SET_UCONFIG_REG` (`0x79`, base
  `0xC000`), and `INDIRECT_BUFFER`/`_CONST` (`0x3F`/`0x33`, bounded depth 4,
  fetching and executing via the shared VMID walker). Unknown opcodes flag
  `CpFaulted` and post `CP_BAD_OPCODE_ERROR` (`src 183`). No shaders, draw
  calls, HQD/MEC queues, or compute dispatches are modeled.

Wave 4 extends `models/amd/Core/Navi22.fs`, `models/amd/Core/Options.fs`, and
`models/amd/Native/Host.fs` while keeping the default 3-arg `Navi22` constructor
and default `--chip navi22` native invocation cold (`C2PMSG_81 = 0`, no
doorbell/IH/PSP/SDMA/CP execution) so `aperture`, `discovery` and `rom` remain
unchanged:
- **GFX10 CP PM4 extensions & IB wait/resume** (`nvd.h`, `gfx_v10_0.c`):
  adds `ATOMIC_MEM` (`0x1E`, 9 dwords, 32/64-bit integer TC ops `SWAP`,
  `CMPSWAP` with `command = 1` retry blocking, `ADD`, `SUB`, `SMIN`, `UMIN`,
  `SMAX`, `UMAX`, `AND`, `OR`, `XOR`, `INC`, `DEC`, natural alignment check,
  and `CpAtomicReturn` capture), `WAIT_REG_MEM` (`0x3C`, reg/mem polling and
  `op1 = 1` write-then-wait), `WAIT_REG_MEM64` (`0x93`, 9 dwords, 64-bit masked
  memory poll), and `COPY_DATA` (`0x40`, 32/64-bit reg, mem/L2, immediate,
  atomic-return `srcSel = 6`, and monotonic timestamp `srcSel = 9`). Wait and
  retry-CAS packets pause ring 0 at the blocking packet or push paused IB
  frames onto a bounded-depth stack so `PollCp()` resumes both nested IBs and
  subsequent ring packets cleanly. Adds a 1 MiB (`0x40000` dwords) IB fetch
  bound and `uint64` address wraparound guards in `readMcBytesV`/
  `writeMcBytesV`.
- **SDMA v5.2 `INDIRECT` hygiene**: rejects nested `SDMA_OP_INDIRECT` packets
  inside an IB immediately (even if truncated below 6 dwords), enforces the
  1 MiB IB fetch bound, and rejects `uint64` address wraparound before
  allocating buffers.
- **OSSSYS v5.0.0 IH rings 1 and 2** (`osssys_5_0_0_offset.h`, `navi10_ih.c`):
  parameterizes IH state into a 3-ring array sharing ring-0 logic across ring
  0 (`0x0080..0x0087`, plus `IH_RB_WPTR_ADDR_{HI,LO}` writeback), ring 1
  (`0x008C..0x0090`, `IH_DOORBELL_RPTR_RING1` at `0x0093`, no wptr writeback),
  and ring 2 (`0x0098..0x009C`, `IH_DOORBELL_RPTR_RING2` at `0x009F`, no wptr
  writeback). Each ring handles independent BAR 2 RPTR doorbells, `RPTR_REARM`
  (bit 21), `RB_OVERFLOW`/`WPTR_OVERFLOW_CLEAR` (bit 31), wrap-around, and
  `Reset()`, sharing a strictly monotonic timestamp counter. Bounds `RB_SIZE`
  shifts to `[4..16]` (64 B .. 256 KiB, matching the `0x3FFFC` offset mask).
  Exposes `IhRing*` accessors and `PostIvToRing(ring, ...)` while keeping
  default engine notifications routed to ring 0.
- **Opt-in `--navi22-engines` native flag** (`models/amd/Core/Options.fs`,
  `models/amd/Native/Host.fs`): passes `opts.Navi22Engines` (default `false`) to
  `Navi22(..., enableMailboxStubs)` and rejects the flag on APUs so active
  Navi 22 engine mode can be exercised via `FakeAmd.Native` without altering
  cold defaults.

Wave 5 extends `models/amd/Core/Navi22.fs` and `drivers/graphics/amd/gpu_amd.fs` while keeping the
default 3-arg `Navi22` constructor and default `--chip navi22` native
invocation cold (`C2PMSG_81 = 0`, `CP_MEC_CNTL` halted, no doorbell/IH/PSP/
SDMA/CP/MEC execution) so `aperture`, `discovery` and `rom` remain unchanged:
- **Opt-in GFX10 MEC / KIQ minimal stub** (`gc_10_3_0_offset.h`,
  `gc_10_3_0_sh_mask.h`, `gfx_v10_0.c`, `v10_structs.h`, `nvd.h`):
  registers `CP_MEC_DOORBELL_RANGE_{LOWER,UPPER}` (`0x1DFC`/`0x1DFD`),
  `CP_ME{1,2}_PIPE0..3_INT_CNTL` (`0x1E25`/`0x1E29`), banked HQD window
  `CP_MQD_BASE_ADDR..CP_HQD_PQ_WPTR_HI` (`0x1FA9..0x1FE0`, matching
  `struct v10_compute_mqd` dwords `128..183`), and GC segment 1
  `RLC_CP_SCHEDULERS` (`0x4CA1`, enable bit `0x80`),
  `CP_MEC_ME{1,2}_UCODE_DATA` (`0x581B`/`0x581D`). `GRBM_GFX_CNTL` selects
  `(me, pipe, queue)` for HQD MMIO reads/writes; `CP_MEC_CNTL` resets halted
  (`MEC_ME2_HALT` bit 28 | `MEC_ME1_HALT` bit 30). Reuses the shared GFX10 PM4
  executor with per-queue `AtomicReturn`, IB pause/resume stack, `RPTR`
  writeback, and EOP delivery via `CP_ME{1,2}_PIPE{n}_INT_CNTL` bit 26. KIQ
  queues support `MAP_QUEUES` (`0xA2`), `UNMAP_QUEUES` (`0xA3`, writing back
  MQD `rptr`/`wptr`), and `QUERY_STATUS` (`0xA4`); these packets fault cleanly
  if submitted on ring 0 or a non-KIQ queue. Active HQDs dispatch via BAR 2
  64-bit doorbells (with unowned doorbells buffered while `kiqPending ()`), and
  `CP_HQD_DEQUEUE_REQUEST` unmaps via MMIO. `PollMec()` resumes paused compute
  queues.
- **IH ring 1 automatic GFXHUB retry-fault routing** (`gc_10_3_0_sh_mask.h`,
  `gfxhub_v2_1.c`, `gmc_v10_0.c`, `amdgpu_gmc.h`): when `enableMailboxStubs`
  is active, IH ring 1 is enabled, `GCVM_L2_PROTECTION_FAULT_CNTL` bit 31
  (`CRASH_ON_RETRY_FAULT`) is clear, and either default protection faults
  (`bits [12:2]`, `0x1FFC`) or `GCVM_L2_PROTECTION_FAULT_CNTL2` bit 19
  (`ENABLE_RETRY_FAULT_INTERRUPT`) is set, GFXHUB faults route automatically
  to IH ring 1 (`ringId = 1`) with `AMDGPU_GMC9_FAULT_SOURCE_DATA_RETRY`
  (`0x80`) and `READ`/`WRITE` (`0x40`/`0x20`) set in `src_data[1]`. Non-retry
  faults or disabled ring 1 continue routing to IH ring 0 with unchanged IV
  encoding.
- **Pure read-only Navi 22 discovery probe helper** (`drivers/graphics/amd/gpu_amd.fs`): adds
  `amdValidateNavi22Discovery` and `amdProbeNavi22` verifying `1002:73df`,
  BAR0/BAR2/BAR5 aperture flags and bounds, `ASIC_STRAP`, `RCC_CONFIG_MEMSIZE`,
  `GCMC_VM_FB_LOCATION_{BASE,TOP}`, `MP0_C2PMSG_33` ready bit 31, and
  `MP0_C2PMSG_81` without writing PCI/MMIO registers, calling `barBytes`,
  adding module mutables, or altering Vega/DCN paths.

Wave 6 extends `models/amd/Core/Navi22.fs` while keeping the default 3-arg
`Navi22` constructor and default `--chip navi22` native invocation cold
(`C2PMSG_81 = 0`, `CP_MEC_CNTL` halted, no doorbell/IH/PSP/SDMA/CP/MEC
execution) so `aperture`, `discovery` and `rom` remain unchanged:
- **GFX10 CP & MEC/KIQ PM4 extensions** (`nvd.h`, `gfx_v10_0.c`,
  `v10_structs.h`):
  - `SET_SH_REG` (`0x76`): writes SH registers in `[0x2C00, 0x3000)`
    (`PACKET3_SET_SH_REG_START = 0x2C00`, `END = 0x3000`), exposed via
    `ReadShReg`, `BarRead`, and `readRegByByteOff`/`writeRegByByteOff` (for
    `COPY_DATA` / `WRITE_DATA` interop). Rejects `cnt = 0` and out-of-range
    writes; cleared on `Reset()`.
  - `COND_EXEC` (`0x22`, 5 dwords — note `0x44` is `PACKET3_ME_INITIALIZE` in
    Linux v7.0 `nvd.h`): skips `dw4 & 0x3FFF` dwords when `*addr == 0`,
    executes when nonzero. At ring level (`ibDepth = 0`), a partial skip block
    waits without advancing `rptr`; inside an IB (`ibDepth > 0`), a skip
    extending past IB end faults cleanly.
  - `DMA_DATA` (`0x50`, 7 dwords): supports `SRC_SEL` `0`/`3` (memory/L2
    coherent) and `2` (immediate 32-bit pattern fill) to `DST_SEL` `0`/`3`,
    chunked through a reusable 4 KiB staging buffer with `uint64` wraparound
    guards and GFXHUB fault latching.
  - `COND_INDIRECT_BUFFER` (14-dword packet sharing opcode `0x3F` with
    4-dword `INDIRECT_BUFFER` — note `0x39` is `PACKET3_MEM_SEMAPHORE` in
    Linux v7.0 `nvd.h`): supports PAL `mode = 1` (if) and `mode = 2` (if/else),
    masked 64-bit dword-aligned comparison (`func != 7`), bounded nesting depth
    4, and full IB pause/resume integration on both ring 0 and MEC/KIQ queues.
  - `CP_HQD_PQ_WPTR_POLL_ADDR` (`0x1FB6`/`0x1FB7`): falls back from
    `MAP_QUEUES` dw5/dw6 to MQD `CP_HQD_PQ_WPTR_POLL_ADDR{,_HI}`, initializes
    `wptr` on MMIO `CP_HQD_ACTIVE` activation, and polls via `hqdVmid` inside
    `PollMec()` using `LastPolledWptr` change tracking so unchanged poll memory
    never clobbers an interleaved BAR 2 doorbell write.
- **SDMA v5.2 `COPY_LINEAR_SUBWIN` and `ATOMIC`** (`navi10_sdma_pkt_open.h`,
  `sdma_v5_2.c`, `vega10_enum.h`):
  - `COPY_LINEAR_SUBWIN` (`op = 1, sub = 4`, 13 dwords): element sizes
    `1..16` bytes (`shift = 0..4`), minus-one pitches/slices/extents, 3D
    cross-page VMID-translated blits, waiting on incomplete packets (`< 13`
    dwords), rejecting TMZ (`bit 18`), byte-swap (`dw12 & 0x03030000`),
    `shift > 4`, and `uint64` address/pitch/slice overflow.
  - `ATOMIC` (`op = 10`, 8 dwords): shares `computeAtomicOp` with GFX10 CP
    for 32/64-bit integer TC ops (`SWAP`, `CMPSWAP`, `ADD`, `SUB`, `SMIN`,
    `UMIN`, `SMAX`, `UMAX`, `AND`, `OR`, `XOR`, `INC`, `DEC`), returning and
    non-returning (`bit 31`), single-pass and looping (`bit 16`) `CMPSWAP`
    with `PollSdma()` resume at both ring and IB level. Rejects TMZ,
    misaligned addresses, `loop = 1` on non-CAS ops, invalid opcodes, and
    `uint64` wraparound.
  - Fixes `runSdma` incomplete-packet handling so `consumed = 0, blocked = false`
    leaves `rptr` positioned before the partial packet instead of advancing past
    it (matching `Sdma4.fs`).

Wave 7 extends `models/amd/Core/Navi22.fs` while preserving the cold default 3-arg
`Navi22` constructor and default `--chip navi22` native invocation:
- **SDMA v5.2 `Sdma4` packet parity** (`navi10_sdma_pkt_open.h`, `sdma_v5_2.c`):
  - `PTEPDE_GEN` (`op = 12, sub = 0`, 10 dwords): writes `count` (`(dw9 & 0x7FFFF) + 1`)
    8-byte entries `(addr + i * incr) | flags` starting at `pe`. Guards incomplete
    packets (`< 10` dwords), misaligned `pe`, `uint64` wraparound on `pe` and
    `addr + (count - 1) * incr`, and GFXHUB write faults.
  - `PTEPDE_COPY` (`op = 12, sub = 1`, 8 dwords): forward-copies `count` 8-byte
    entries from `src` to `dst` masked by `mask` (`dw5..dw6`). Guards incomplete
    packets (`< 8` dwords), misaligned `src`/`dst`, `uint64` wraparound, and
    GFXHUB read/write faults.
  - `TIMESTAMP` (`op = 13`, 3 dwords): `sub = 0` (`SET`) is a no-op; `sub = 1`
    (`GET`) and `sub = 2` (`GET_GLOBAL`) write a deterministic monotonic 64-bit
    counter (`ihTimestamp`) to an 8-byte-aligned address (`dw1 & 0xFFFFFFF8`).
    Guards incomplete packets (`< 3` dwords), unsupported subops (`> 2`),
    `uint64` wraparound, and GFXHUB write faults.
  - `SRBM_WRITE` (`op = 14, sub = 0`, 3 dwords): writes `dw2` to register dword
    offset `dw1 & 0x3FFFF` through `writeRegByByteOff`, honoring the 4-bit
    `BYTE_EN` mask in header bits `[31:28]` (read-modify-write via
    `readRegByByteOff` when `BYTE_EN != 0xF`). Guards incomplete packets
    (`< 3` dwords) and unsupported subops.
- **GFX10 CP PM4 extensions & chained IBs** (`nvd.h`, `gfx_v10_0.c`):
  - `SET_PREDICATION` (`0x20`, 4 dwords, GFX ring only): supports `kind = 0`
    (disable -> `cpGfxPredicate = true`), `kind = 3` (Boolean64), and `kind = 4`
    (Boolean32) over a 40-bit MC address with `PRED_BOOL` polarity (`ctl & 0x100`).
    Type-3 packets with bit 0 set are skipped on GFX ring 0 when
    `cpGfxPredicate = false`, strictly *after* checking packet completeness so
    split packets wait until complete before skipping. Rejects MEC/KIQ context,
    invalid `kind`, `ctl` bit 31 set, wrong length, and unmapped addresses;
    reset to `true` on `Reset()` and exposed via `CpGfxPredicate`.
  - `CONTEXT_CONTROL` (`0x28`, 3 dwords): clears GFX predication back to `true`
    when `isGfxCtx && (dw1 & 0x80000002) == 0x80000002` (`LOAD_ENABLE |
    LOAD_PER_CONTEXT_STATE`); preserves predication otherwise and rejects wrong
    lengths.
  - `EVENT_WRITE_EOP` (`0x47`, >= 6 dwords): writes 32-bit (`dataSel = 1`),
    64-bit (`dataSel = 2`), or monotonic `ihTimestamp` (`dataSel = 3`) to
    `(dw2 & 0xFFFFFFFC) | ((dw3 & 0xFFFF) << 32)` and raises CP EOP interrupt
    with `dw4` cookie when `INT_SEL` (`dw3[25:24]`) is nonzero. Rejects
    packets shorter than 6 dwords and latches GFXHUB faults.
  - **Chained `INDIRECT_BUFFER` / `COND_INDIRECT_BUFFER`** (`chain = bit 20` of
    size dword): when `ibDepth > 0 && chain = true`, replaces the current IB
    frame rather than pushing a nested frame — dropping any remaining tail in
    the caller IB, preserving the current frame's `vmid`, and keeping `ibDepth`
    unchanged so PAL-style `While`/`EndWhile` loops execute iteratively in
    `resumeIbStack` without hitting the nesting limit of 4. Separate `incomplete`
    tracking distinguishes partial-packet waits from `maxCpSteps` (`4096`)
    step-budget yields.

Wave 8 extends `models/amd/Core/Navi22.fs` while preserving the cold default 3-arg
`Navi22` constructor and default `--chip navi22` native invocation:
- **SDMA v5.2 `PTEPDE` & broadcast parity** (`navi10_sdma_pkt_open.h`,
  `sdma_v5_2.c`, matching `Sdma4.fs`):
  - `PTEPDE_RMW` (`op = 12, sub = 2`, 8 dwords): reads `count`
    (`(dw7 & 0x7FFFF) + 1`) 8-byte entries at `pe` (`dw1..dw2`), writes
    `(old & mask) | value` (`mask` = `dw3..dw4`, `value` = `dw5..dw6`) matching
    the AND-mask convention of `PTEPDE_COPY`. Guards incomplete packets
    (`< 8` dwords), misaligned `pe`, `uint64` wraparound, and GFXHUB read/write
    faults.
  - `PTEPDE_COPY_BACKWARDS` (`op = 12, sub = 3`, 8 dwords): shares decoding
    and guards with `PTEPDE_COPY` (`sub = 1`) but iterates from `count - 1`
    down to `0` so overlapping copies with `dst > src` preserve unread source
    entries while applying `mask`.
  - Unsupported `SDMA_OP_PTEPDE` subops (`> 3`) report explicitly and fault.
  - `COPY_LINEAR` broadcast (`op = 1, sub = 0`, header bit 27, 9 dwords) was
    already present matching `Sdma4.fs`; Wave 8 adds direct unit coverage for
    incomplete waits, cross-page VMID 2 broadcast, `dst2` swap-bit rejection
    (`dw2` bits `[9:8]`), and unmapped `dst2` GFXHUB write faults.
- **GFX10 CP `Gfx9.fs` parity** (`nvd.h`, `gfx_v10_0.c`):
  - `SET_CONFIG_REG` (`0x68`, base `0x2000`, end `0x2C00`): writes through
    `writeRegByByteOff` (updating live GC segment 0 registers such as
    `GRBM_GFX_CNTL` or storing unmodeled entries in `configRegs`, while
    ignoring read-only status registers `GCVM_L2_STATUS`, `GRBM_STATUS`, and
    `CP_STAT`). Rejects `cnt = 0` and out-of-range writes; exposed via
    `ReadConfigReg` and `BarRead`.
  - `SET_CONTEXT_REG` (`0x69`, base `0xA000`, end `0xA400`): stores context
    state in `contextRegs` (disjoint from modeled GC segment 1 registers).
    Rejects `cnt = 0` and out-of-range writes; exposed via `ReadContextReg`,
    `BarRead`, and `readRegByByteOff`/`writeRegByByteOff`.
  - `DISPATCH_DIRECT` (`0x15`) / `DISPATCH_INDIRECT` (`0x16`): matches
    `Gfx9.fs` stub reporting parity — increments `CpDispatches` and logs once
    via `report` without faulting or posting `CP_BAD_OPCODE_ERROR`, allowing
    subsequent packets on GFX ring 0 and MEC queues to proceed. Predicated-off
    GFX packets skip cleanly before incrementing `CpDispatches`.
  - **PM4 type-0 register writes** (`pktType = 0`): writes `(cnt + 1)`
    consecutive dwords starting at `h & 0xFFFF` via `writeRegByByteOff`,
    waiting on incomplete packets across ring doorbells (matching `Gfx9.fs`).
  - `writeRegByByteOff` centrally ignores writes to read-only status registers
    (`GCVM_L2_STATUS`, `GRBM_STATUS`, `CP_STAT`). `Reset()` clears
    `configRegs`, `contextRegs`, and `CpDispatches`.

Wave 9 extends `models/amd/Core/Navi22.fs` and `drivers/graphics/amd/gpu_amd.fs` while preserving
the cold default 3-arg `Navi22` constructor and default `--chip navi22` native
invocation:
- **GFX10 CP `Gfx9.fs` / `nvd.h` parity**:
  - `SET_UCONFIG_REG` (`0x79`, base `0xC000`): added upper-bound validation
    against `PACKET3_SET_UCONFIG_REG_END` (`0xC400` in `nvd.h`), reporting and
    faulting on `regBase + cnt > 0xC400` as well as `cnt = 0`.
  - `COND_WRITE` (`0x45`, 9 dwords): evaluates unsigned comparison `func`
    (`dw1[2:0]`, rejecting `func = 7`) on `(polled & mask)` vs `(ref & mask)`
    from register (`poll_space = 0`) or memory (`poll_space = 1`, `dw1` bit 4),
    and writes `dw8` to register (`write_space = 0`) or memory
    (`write_space = 1`, `dw1` bit 8) only when the test succeeds (never stalls
    when false; faults on invalid length/func or GFXHUB read/write faults).
  - `PFP_SYNC_ME` (`0x42`) and cache-sync no-op parity with `Gfx9.fs`: accepts
    opcodes `0x11`, `0x12`, `0x42`, `0x43`, `0x46`, `0x4A`, `0x58`, `0x80`,
    `0x81`, `0x83`, `0x84`, `0x85`, `0x86`, `0x88`, `0x8B`, `0x90`, `0x98`,
    `0xA0`, and `0xD7` as in-order coherent no-ops without faulting or logging
    unsupported opcodes.
- **SDMA v5.2 `Sdma4.fs` parity**:
  - `SDMA_OP_DUMMY_TRAP` (`16u`, 1 dword): consumes 1 dword cleanly without
    incrementing `SdmaTraps` or posting an IH interrupt.
  - `SDMA_OP_POLL_REGMEM` (`8u`) `HDP_FLUSH` (header bit 26): in register-poll
    mode (`memPoll = 0`), writes `refv` (`dw3`) to byte offset `dw2 & ~3`
    before reading `dw1 & ~3`; in memory-poll mode (`memPoll = 1`), ignores
    bit 26 (matching `Sdma4.fs`).
  - Verified `SDMA1` (instance 1) ring/doorbell/trap smoke parity including
    independent `SDMA1_UCODE_DATA` gating, `IH_CLIENTID_SDMA1` (`0x09`) /
    `SDMA1_5_0_SRCID_SDMA_TRAP` (`224`) IV delivery, `SDMA1` idle status bit,
    and isolation from `SDMA0`.
- **rbt-os read-only Navi 22 discovery table validator (`drivers/graphics/amd/gpu_amd.fs`)**:
  - Added `amdValidateNavi22DiscoveryTable` and `amdProbeNavi22Table` with zero
    new module-level mutables and strictly read-only `kRd8`/`kRd16`/`kRd32`
    accesses validating the `amdgpu_discovery` binary header, 16-bit byte
    checksum, single-die IP table checksum, optional GC/harvest/VCN table
    signatures/checksums/non-overlap, and Navi 22 GC `10.3.2` + MP0 `11.0.11`
    (`base0 = 0x16000`) entries (matching `DiscoveryBinary.validateNavi22`).

Wave 10 extends `models/amd/Core/Navi22.fs` and `models/amd/Tests/Program.fs` while
keeping the default 3-arg `Navi22` constructor and `--chip navi22` invocation
cold:
- **NBIO generic `GPU_HDP_FLUSH_REQ` / `GPU_HDP_FLUSH_DONE` loopback (`models/amd/Core/Navi22.fs`)**:
  - `nbio_2_3_offset.h` is not present in `models/amd/regs/` or local kernel
    headers (`raven_regs.fs` contains only NBIO 7.0 `0x00E26`/`0x00E27`), so no
    unverified NBIO 2.3 hex offsets are hardcoded.
  - Added `nbioRegs` backing and `ConfigureHdpFlushLoopback(reqByteOff, doneByteOff)`
    so verified caller-supplied offsets loop back `REQ -> DONE` across both
    `writeRegByByteOff` and BAR5 `BarWrite`/`BarRead` (resetting values to `0` on
    `Reset()`).
  - In `SDMA_OP_POLL_REGMEM` (`8u`) register-poll mode with `HDP_FLUSH` (bit 26)
    and no explicit pair configured, unmodeled non-GC adjacent pairs
    (`doneOff = reqOff + 4`) loop back `refv` into `nbioRegs.[reqOff]` and
    `nbioRegs.[doneOff]` so `sdma_v5_2_ring_emit_hdp_flush` completes end-to-end
    without external register writes while preserving Wave 9's modeled-register
    blocking test (`SDMA0_GFX_RB_WPTR_POLL_ADDR_HI`/`LO`).
- **IH ring 1 / GCVM `SDMA1` retry-fault recovery stress test (`models/amd/Tests/Program.fs`)**:
  - Added `testNavi22Sdma1RetryFaultStress` exercising VMID 2 read/write retry
    faults from `SDMA1`, `MORE_FAULTS` latching with preserved first-fault
    address, UTCL2 IV routing exclusively to IH ring 1, intentional ring-1
    overflow/clear (`IH_RB_CNTL_RING1` bit 31), BAR2 `RPTR_REARM` doorbell drain
    across ring-1 wraparound, GCVM fault clear + TLB invalidation + remap +
    `SDMA1` recovery, and continuous `SDMA0` isolation on IH ring 0.
- **Discovery table corrupted-edge-case parity tests (`models/amd/Tests/Program.fs`)**:
  - Added `testDiscoveryEdgeCases` mirroring `drivers/graphics/amd/gpu_amd.fs`
    `amdValidateNavi22DiscoveryTable` / `amdProbeNavi22Table` preconditions
    against `DiscoveryBinary.validateNavi22` across touching optional tables,
    GC/harvest/VCN overlaps, negative signed 32-bit optional length
    (`0x8000_0000u`), bad checksums, truncated headers, `numDies = 2`, v4 64-bit
    base stride (`table + 78` bit 0, 30-bit MP0 base mask), and null/cap bounds.
  - Audited `drivers/graphics/amd/gpu_amd.fs` lines 164–339; no edge-case bugs were found, so
    `drivers/graphics/amd/gpu_amd.fs` was left unmodified.

Wave 11 extends `models/amd/Core/Navi22.fs` and `models/amd/Tests/Program.fs` while
keeping the default 3-arg `Navi22` constructor and `--chip navi22` invocation
cold:
- **IH ring 2 stress tests & `RPTR_REARM` wrap modulo fix (`models/amd/Core/Navi22.fs`, `models/amd/Tests/Program.fs`)**:
  - Added `ihUnread` helper checking `((rptrVal &&& 0x3FFFCu) % size) <> (r.Wptr % size)`
    (when `size >= 64u`) in both the BAR2 `IH_DOORBELL_RPTR*` handler and the
    BAR5 `IH_RB_RPTR*` MMIO handler, preventing spurious vector-0 re-raises when
    an unmasked wrapped `RPTR` (e.g. `size + wptr`) is written.
  - Added `testNavi22IhRing2Stress` covering enable/intr/base/size gating,
    disabled doorbell ignoring, overflow + bit-31 clear, `WPTR_OVERFLOW_ENABLE=0`
    drop-without-flag, direct `IH_RB_WPTR_RING2` MMIO masking/clear, wraparound
    `RPTR_REARM` drain via BAR2 doorbell and BAR5 MMIO (including unmasked wrap
    offsets and `RPTR_REARM=0` silence), strict isolation from IH rings 0 & 1
    and ring 0's `IH_RB_WPTR_ADDR_LO/HI` writeback pointer, and `Reset()`
    cleanup.
- **Multi-VMID concurrent `GCVM_L2_PROTECTION_FAULT` stress test (`models/amd/Tests/Program.fs`)**:
  - Added `testNavi22MultiVmidFaultStress` interleaving read and write retry
    faults across VMIDs 1 (`SDMA0`), 2 (`SDMA1`), and 3 (`GFX10` mapped IB
    `WRITE_DATA` + unmapped IB fetch), verifying first-fault latching,
    `MORE_FAULTS` preservation, per-IV VMID/PASID/address/R-W/`RETRY` tagging
    on IH ring 1, fault clearing and fresh 48-bit high-nibble re-latching,
    per-engine/per-VMID `GCVM_INVALIDATE_ENG{0..2}_REQ/ACK` isolation (note:
    `Navi22` walks live page tables with no cached TLB, so isolation is modeled
    at the `REQ`/`ACK` register level), remap + clean resume of all three
    engines onto IH ring 0, and `Reset()` cleanup.
- **GFX10 `PACKET3_WAIT_REG_MEM` HDP flush parity (`models/amd/Core/Navi22.fs`, `models/amd/Tests/Program.fs`)**:
  - Extracted `writeHdpFlushReq` from `SDMA_OP_POLL_REGMEM` and shared it with
    `PACKET3_WAIT_REG_MEM` (`op1=1, memSpace=0`) so `gfx_v10_0_ring_emit_hdp_flush`
    matches `sdma_v5_2_ring_emit_hdp_flush` for both explicitly configured
    `ConfigureHdpFlushLoopback` pairs and unconfigured adjacent non-modeled
    non-GC pairs (`doneOff = reqOff + 4`), while preserving modeled-register
    and `op1=0` blocking semantics.
  - Added `testNavi22Gfx10WaitRegMemHdpFlushParity` covering explicit non-adjacent
    `ConfigureHdpFlushLoopback`, masked compare, `op1=0` poll-only blocking and
    external BAR5 wake, mismatched-DONE blocking, unconfigured adjacent loopback,
    non-adjacent and modeled-register blocking, `Reset()` cleanup, and cold
    3-arg `Navi22` silence.

Wave 12 extends `models/amd/Core/Ih.fs`, `models/amd/Core/Sdma4.fs`,
`models/amd/Core/Gfx9.fs`, and `models/amd/Tests/Program.fs` while keeping the default
3-arg `Navi22` constructor and `--chip navi22` invocation cold:
- **Multi-VMID (`SDMA0`/`SDMA1`/`GFX10`/`MEC`) retry-fault IH ring-1 overflow/wraparound & `CRASH_ON_RETRY` stress test (`models/amd/Tests/Program.fs`)**:
  - Audited `Navi22.fs` `GCVM_L2_PROTECTION_FAULT_CNTL` bit 31
    (`CRASH_ON_RETRY_FAULT`, `0x80000000`) handling: dynamic transitions
    between retry mode (IH ring 1, `src_data[1]` with `RETRY` + `READ`/`WRITE`)
    and crash-on-retry mode (IH ring 0, `src_data[1]` = high address nibble
    only, preserving first-fault latch when bit 0 is clear and clearing it when
    bit 0 is set) are already modeled cleanly with no `Navi22.fs` change needed.
  - Added `testNavi22MultiVmidOverflowCrashOnRetryStress` interleaving read and
    write faults across VMIDs 1 (`SDMA0`), 2 (`SDMA1`), 3 (`GFX10` CP ring 0),
    and 4 (`MEC`/`HQD` compute queue `1.1.0` mapped via KIQ `MAP_QUEUES`),
    filling IH ring 1 (256 B, 7 usable slots), overflowing, partially draining
    via BAR2 doorbell, clearing overflow (`IH_RB_CNTL_RING1` bit 31), wrapping
    `wptr` across slot 7→0→1→2 and overflowing a second time, draining with an
    unmasked wrapped `RPTR` (`size + wptr`), exercising dynamic `CRASH_ON_RETRY`
    transitions (`0 → 1 → 0 → 1`, with and without bit 0 clear, while ring 1 is
    enabled and overflowed), invalidating `GCVM_INVALIDATE_ENG{0..3}`, remapping
    and resuming all four engines onto IH ring 0, and checking `Reset()`.
- **Vega Raven/Picasso `RPTR_REARM` & unmasked-`rptr` wraparound audit (`models/amd/Core/Ih.fs`, `models/amd/Core/Sdma4.fs`, `models/amd/Core/Gfx9.fs`, `models/amd/Tests/Program.fs`)**:
  - Audited `Sdma4.fs` and `Gfx9.fs` (neither implements IH `RPTR_REARM`, which
    resides in `Ih.fs`).
  - Fixed the exact matching `ihUnread` / `RPTR_REARM` wraparound bug in
    `Ih4.DoorbellRptr` (`models/amd/Core/Ih.fs`) and applied modulo `ringSize` to
    `rptr`/`wptr` inside `Ih4.Post` so unmasked wrapped `RPTR` values neither
    spuriously re-raise vector 0 nor bypass ring-full overflow detection.
  - Fixed latent unmasked-`rptr` wraparound comparisons in `Sdma4.fs`
    (`SDMA0_STATUS_REG` IDLE check after `MINOR_PTR_UPDATE=1` writes) and
    `Gfx9.fs` (`kiqPending`, missing-firmware lint check, and `GRBM_STATUS`
    `busy ()` check).
  - Added `testVegaWraparoundRegressions` covering `raven` and `picasso` for
    `Ih4` wrapped `RPTR_REARM` silence/fire and wrapped overflow protection,
    `Sdma4` wrapped idle status, and `Gfx9` wrapped HQD idle status.

Wave 13 extends `models/amd/Core/Navi22.fs` and `models/amd/Tests/Program.fs` while
keeping the default 3-arg `Navi22` constructor and `--chip navi22` invocation
cold:
- **Navi 22 unmasked-`rptr` wraparound guards (`models/amd/Core/Navi22.fs`)**:
  - Audited all `sdmaState`, `cpWptr`/`cpRptr`, `hqdQueues`, and `ihRings`
    pointer comparisons in `Navi22.fs` for parity with Wave 12's
    `Gfx9.fs`/`Sdma4.fs` fixes.
  - Fixed `kiqPending ()` to compare `q.Rptr % sizeDw <> q.Wptr % sizeDw` so an
    unmasked wrapped `CP_HQD_PQ_RPTR` equal to `wptr` modulo ring size does not
    falsely report pending KIQ work or swallow unrouted BAR2 doorbells.
  - Fixed `SDMA0_STATUS_REG` idle checks for both `SDMA0` and `SDMA1` to compare
    `s.Rptr % size = s.Wptr % size` so unmasked wrapped `rptr` writes under
    `SDMA0_GFX_MINOR_PTR_UPDATE=1` report idle (`1u`) accurately.
  - Confirmed `runSdma`, `runCp`, `runHqdQueue`, and `ihUnread`/`postIvToRing`
    already apply modulo ring size on both pointers; `grbmStatusReg` and
    `cpStatReg` remain constant `0u` stubs.
- **MEC/HQD ring-fetch faults, unmasked `CP_HQD_PQ_RPTR`/`SDMA` wrap & `IH_RB_WPTR_RING1` MMIO-write overflow-clear stress (`models/amd/Tests/Program.fs`)**:
  - Added `testNavi22MecRingFetchFaultAndWraparoundStress` covering:
    - `SDMA0`/`SDMA1` `SDMA0_STATUS_REG` idle/busy transitions across unmasked
      wrapped `SDMA0_GFX_RB_RPTR` writes (`MINOR_PTR_UPDATE=1`).
    - KIQ `kiqPending ()` staying false on unmasked wrapped `CP_HQD_PQ_RPTR`
      (unrouted BAR2 doorbells reported immediately) plus wrapping `MAP_QUEUES`
      packets across slot `31 → 0`.
    - `MEC`/`HQD` ring-fetch VM faults in three shapes: direct unmapped ring
      base (`VMID 5`, queue `1.2.0`), 256B-aligned 128-dword ring straddling a
      4 KiB page boundary from mapped page 0 into unmapped page 1 (`VMID 4`,
      queue `1.1.0` at `va4Base + 0xF00`), and wrapped second-segment fetch
      fault after unmapping page 0 and wrapping `[124..127, 0..5]`, followed by
      remap, `GCVM_INVALIDATE_ENG0_REQ`, wrapped recovery, and EOP completion.
    - Unmasked wrapped `CP_HQD_PQ_RPTR` on active compute queue `1.1.0` (no
      spurious execution when equal mod ring size, clean execution on
      double-wrapped `wptr`).
    - Multi-engine (`MEC`/`SDMA0`/`SDMA1`/`GFX10`) IH ring-1 fill, overflow,
      overflow-clear via **MMIO write to `IH_RB_WPTR_RING1`** (both unmasked
      wrapped `256u + 224u` verifying `RPTR_REARM` silence/fire across wrapped
      doorbell `RPTR`, and masked `96u` after a second wraparound overflow with
      triple-wrapped drain), and `Reset()` cleanup.

Wave 14 extends `models/amd/Core/Navi22.fs` and `models/amd/Tests/Program.fs` while
keeping the default 3-arg `Navi22` constructor and `--chip navi22` invocation
cold:
- **`CP` ring-0 & `SDMA0`/`SDMA1` `WPTR_POLL_ADDR` polling and ring-fetch fault hygiene (`models/amd/Core/Navi22.fs`)**:
  - Added shadow `wptr` polling for `GFX10` CP ring 0 (`CP_RB_WPTR_POLL_ADDR_{LO,HI}`)
    and `SDMA0`/`SDMA1` (`SDMA0_GFX_RB_WPTR_POLL_ADDR_{LO,HI}` gated on
    `SDMA0_GFX_RB_WPTR_POLL_CNTL` `ENABLE` bit 0 or `F32_POLL_ENABLE` bit 1 so
    tests repurposing `POLL_ADDR_{HI,LO}` with `POLL_CNTL=0` stay unaffected),
    mirroring Wave 6's `pollHqdWptr` non-clobber and fault semantics.
  - Updated `runSdma` ring-fetch and poll fault paths to clear `s.Blocked <- false`
    (matching `runCp` and `runHqdQueue`).
- **`IH_RB_WPTR_RING{0,1,2}` parity audit with `Ih4` (`models/amd/Core/Navi22.fs`)**:
  - Audited `ihWptrRegOf`, `ihWriteback`, `postIvToRing`, `IH_RB_CNTL` bit-31
    `WPTR_OVERFLOW_CLEAR`, `IH_RB_WPTR` MMIO masking/clear, `IH_RB_RPTR`
    doorbell/MMIO `RPTR_REARM`, and cross-ring writeback isolation across rings
    0..2 against `models/amd/Core/Ih.fs`.
  - Fixed `ihUnread` to return `false` when `ihRingSizeOf r < 64u` so rings with
    invalid `RB_SIZE` (which `postIvToRing` drops) never raise spurious
    `RPTR_REARM` interrupts.
  - Confirmed `IH_RB_CNTL` bit-31 clear and `IH_RB_WPTR` MMIO write parity with
    `Ih4` (both preserve unmasked wrapped offsets, clear `RB_OVERFLOW` bit 0,
    mask MMIO writes with `0x3FFFCu`, and defer DMA writeback until the next
    IV post).
- **Stress tests (`models/amd/Tests/Program.fs`)**:
  - Added `testNavi22CpAndSdmaRingFetchFaultAndPollStress` covering direct
    unmapped ring-fetch faults, 256B-aligned 512B page-straddling rings,
    wrapped second-segment fetch faults, remap + `GCVM_INVALIDATE_ENG0_REQ` +
    wrapped recovery, `WPTR_POLL_ADDR` gating/update/doorbell non-clobber/fault/
    resume for `CP` ring 0 (`VMID 3`/`4`), `SDMA0` (`VMID 1`, `F32_POLL_ENABLE`),
    and `SDMA1` (`VMID 2`, `ENABLE`), plus `Reset()` and cold 3-arg checks.
  - Added `testNavi22IhWptrParityAndBounds` covering ring 0 unmasked wrapped
    `IH_RB_WPTR` MMIO clear, `ihWb` deferral parity with `Ih4`, bit-31 clear,
    `0x3FFFCu` masking, wraparound writeback updates, rings 1 & 2 cross-ring
    isolation from `wb0`, invalid `RB_SIZE` `RPTR_REARM` silence, and `Reset()`.

Wave 15 extends `models/amd/Core/Navi22.fs`, `models/amd/Tests/Program.fs` and
`models/amd/DERIVED.md` while keeping the default 3-arg `Navi22` constructor and
`--chip navi22` invocation cold:
- **`SDMA`/`CP`/`MEC` `RPTR` writeback fault latching & paused-IB `WPTR_POLL_ADDR` hygiene (`models/amd/Core/Navi22.fs`)**:
  - Changed `sdmaWriteRptr` (`SDMA0_GFX_RB_RPTR_ADDR_{LO,HI}`, gated on
    `SDMA0_GFX_RB_CNTL` bit 12, `rbVmid`), `cpWriteRptr` (`CP_RB0_RPTR_ADDR{,_HI}`,
    gated on `CP_RB0_CNTL` bit 27 = 0, VMID 0 GART), and `writeHqdRptr`
    (`CP_HQD_PQ_RPTR_REPORT_ADDR{,_HI}`, `hqdVmid q`) to return `bool` instead of
    discarding `writeMcU64V`/`writeMcU32V` failures. On unmapped (or
    page-straddling) writeback faults, the MMIO `RPTR` register and ring pointer
    still reflect executed packets, GFXHUB latches the `RW=1` fault + retry IV,
    and `s.Faulted` / `cpFaulted` / `q.Faulted` latches `true` until a
    subsequent run completes execution and writeback cleanly.
  - Preserved already-latched `Faulted` state across blocked polls while an
    active IB remains paused (`if ibBlocked then Faulted || ibFaulted else ibFaulted`)
    in `runSdma`, `runCp` and `runHqdQueue`, preventing a retry tick of a paused
    IB from clearing an `RPTR` writeback fault latched at IB launch.
  - Added `PollForce` to `Navi22HqdQueue` and refreshed `q.WptrPollAddr`,
    `q.LastPolledWptr`, and `q.PollForce <- true` on MMIO writes to
    `CP_HQD_PQ_WPTR_POLL_ADDR{,_HI}`, matching `CP_RB_WPTR_POLL_ADDR_{LO,HI}` and
    `SDMA0_GFX_RB_WPTR_POLL_ADDR_{LO,HI}` so live poll-address retargeting
    (including same-value `wptr` or unmapped poll addresses) works uniformly
    across paused `runSdmaIb` and `resumeIbStack` without corrupting active IB
    state or losing pending ring work.
- **`IH_RB_WPTR` overflow-clear writeback deferral audit (`models/amd/Core/Ih.fs`, `models/amd/Core/Navi22.fs`)**:
  - Confirmed exact overflow-clear WB deferral parity between `Ih4` and `Navi22`:
    - Normal IV post: updates `IH_RB_WPTR` MMIO register, writes DMA writeback
      (`IH_RB_WPTR_ADDR_{LO,HI}` when WB enabled; ring 0 only in `Navi22`), and
      raises vector 0.
    - Ring-full overflow: sets `RB_OVERFLOW` bit 0 (when `WPTR_OVERFLOW_ENABLE`
      bit 16 is set), increments `Dropped`, reports `wptr ||| 1u` via MMIO read,
      writes `wptr ||| 1u` to the DMA WB address, and raises vector 0.
    - `IH_RB_CNTL` bit 31 (`WPTR_OVERFLOW_CLEAR`) write: clears `RB_OVERFLOW`
      and updates the MMIO `IH_RB_WPTR` register (preserving unmasked `wptr`),
      while **deferring** DMA WB until the next IV post or overflow event.
    - `IH_RB_WPTR` MMIO write: masks `wptr` to `0x3FFFCu`, clears `RB_OVERFLOW`,
      updates the MMIO register, and **defers** DMA WB until the next IV post
      or overflow event.
  - Rationale (Linux v7.0 `vega10_ih.c`, `navi10_ih.c`): the driver clears
    `RB_OVERFLOW` by pulsing `IH_RB_CNTL.WPTR_OVERFLOW_CLEAR` (`1 -> 0`) and
    masks `RB_OVERFLOW` out of its local `wptr` copy rather than waiting for a
    synchronous DMA writeback triggered by the clear. Deferring DMA WB avoids
    spurious host-memory writes on register clear while guaranteeing the next
    hardware IV event overwrites any stale overflow bit in memory.
  - Minor internal (non-breaking) differences left untouched in `Ih4.fs`:
    `Ih4.Post` on overflow and `OnWrite(IH_RB_WPTR)` leave raw backing storage
    unmasked/stale because `OnRead(IH_RB_WPTR)` always returns `wptrReg ()`;
    `Navi22.ihWriteback` additionally guards `wb <> 0UL` and `Navi22.ihRingSizeOf`
    bounds `RB_SIZE` shift to `[4..16]`. Both treat `WPTR_OVERFLOW_CLEAR` as
    write-1-triggered rather than requiring a trailing write-0 to re-arm.
- **Stress tests (`models/amd/Tests/Program.fs`)**:
  - Extended `testVegaWraparoundRegressions` to verify `Ih4` WB deferral across
    both `IH_RB_CNTL` bit 31 and unmasked wrapped `IH_RB_WPTR` MMIO clears,
    plus WB refresh on the next `ih.Post`.
  - Added `testNavi22RptrWbFaultAndPausedIbPollStress` covering disabled-WB
    silence, unmapped `SDMA0`/`SDMA1` `SDMA0_GFX_RB_RPTR_ADDR_{LO,HI}`
    (including page-straddling `+0xFFC` 8-byte writeback fault), unmapped `CP`
    `CP_RB0_RPTR_ADDR{,_HI}` (VMID 0 GART), unmapped `MEC` HQD
    `CP_HQD_PQ_RPTR_REPORT_ADDR{,_HI}` (VMID 4), remap +
    `GCVM_INVALIDATE_ENG0_REQ` recovery, fault persistence across paused-IB
    polls, live `WPTR_POLL_ADDR` retargeting (same numeric `wptr` / `PollForce`
    and unmapped poll deferral) across paused `runSdmaIb` and nested
    `resumeIbStack`, `Reset()`, and cold 3-arg silence.

Wave 16 extends `models/amd/Core/Ih.fs`, `models/amd/Tests/Program.fs` and
`models/amd/DERIVED.md` while keeping the default 3-arg `Navi22` constructor and
`--chip navi22` invocation cold:
- **`Ih4` `RB_SIZE` bounds clamping & `wbAddr <> 0UL` safety guard (`models/amd/Core/Ih.fs`)**:
  - Audited `Ih4` against `Navi22.ihRingSizeOf`, `ihUnread`, `ihWriteback` and
    `postIvToRing` (all already guarded in `Navi22.fs`).
  - Clamped `Ih4.ringSize ()` to `[4..16]` (returning `0u` outside `[64 B, 256 KiB]`,
    preventing sub-64B ring corruption and the `RB_SIZE = 30` divide-by-zero),
    required `size >= 64u` in `ihUnread` (suppressing spurious `RPTR_REARM` on
    invalid `RB_SIZE`), dropped IVs cleanly in `Ih4.Post` when `size < 64u`,
    and added `wb <> 0UL` guard in `Ih4.writeback ()` so `WPTR_WRITEBACK_ENABLE`
    with a zero writeback address cannot clobber physical address `0`.
  - Extended `testVegaWraparoundRegressions` (run for both `raven` and `picasso`)
    to cover `wbAddr = 0UL` safety, invalid `RB_SIZE` shifts
    `{0, 3, 17, 30, 31}` (drop + silent `RPTR_REARM`), and valid boundary sizes
    `4` (64B wrap/overflow/rearm) and `16` (256 KiB top-slot wrap to 0 & rearm).
- **Simultaneous fault & `CRASH_ON_RETRY` stress (`models/amd/Tests/Program.fs`)**:
  - Added `testNavi22SimultaneousFaultAndCrashOnRetryStress` covering:
    - `CP_HQD_ACTIVE` (`0 -> 1`, empty ring, paused-IB clear, remap recovery)
      and `KIQ` `MAP_QUEUES` / `UNMAP_QUEUES` re-map with unmapped
      `CP_HQD_PQ_RPTR_REPORT_ADDR` (VMID 4), keeping KIQ itself unfaulted.
    - Simultaneous `SDMA0` (VMID 1) and `CP` (VMID 3 IB + VMID 0 GART
      `CP_RB0_RPTR_ADDR`) unmapped `RPTR` writeback combined with an IB packet
      fault: verifies first-fault address preservation, `MORE_FAULTS` bit 0
      latching on the second fault IV, halted trailing packets, remap +
      `GCVM_INVALIDATE_ENG0_REQ` + fault-latch clear recovery.
    - `GCVM_L2_PROTECTION_FAULT_CNTL.CRASH_ON_RETRY = 1` across `SDMA0`, `CP`,
      and `MEC` HQD `RPTR` writeback and `WPTR_POLL_ADDR` read faults: verifies
      routing to IH ring 0 (without `RETRY`/`RW` source-data bits), IH ring 1
      silence, `MORE_FAULTS` bit 0 latching, dynamic flip back to
      `CRASH_ON_RETRY = 0` restoring IH ring 1 retry routing, and `Reset()`.

Wave 17 extends `models/amd/Core/Ih.fs`, `models/amd/Core/Sdma4.fs`,
`models/amd/Core/Gfx9.fs`, `models/amd/Core/Navi22.fs`, `models/amd/Tests/Program.fs`
and `models/amd/DERIVED.md` while keeping the default 3-arg `Navi22` constructor
and `--chip navi22` invocation cold:
- **`Ih4.Post` `ringBase () = 0UL` guard (`models/amd/Core/Ih.fs`)**:
  - Drops IVs cleanly when `ringBase () = 0UL` (parity with
    `Navi22.postIvToRing`), preventing writes to physical address `0` without
    advancing `wptr`, performing writeback, or raising an interrupt vector.
- **`Sdma4` & `Gfx9` ring-size bounds and `Sdma4.writeRptr` guard
  (`models/amd/Core/Sdma4.fs`, `models/amd/Core/Gfx9.fs`)**:
  - Clamped `Sdma4.rbSizeBytes ()` to `[4..20]` (`[64 B, 4 MiB]`, returning
    `0UL` outside range; parity with `Navi22.runSdma` minimum `64UL` and
    `Navi22.maxHqdRingDw` 4 MiB sanity bound). Guarded `Sdma4.run ()` on
    `size < 64UL` before firmware check, reported `SDMA0_STATUS_REG` idle when
    `size < 64UL`, and added `a <> 0UL` guard in `Sdma4.writeRptr ()` (parity
    with `Navi22.sdmaWriteRptr` and `Gfx9.reportRptr`).
  - Clamped `Gfx9.sizeDwOf` to `[3..19]` (`[16 dw (64 B), 0x100000 dw (4 MiB)]`,
    returning `0UL` outside range; parity with `Navi22.runCp`/`runHqdQueue` and
    `Navi22.maxHqdRingDw`, eliminating `2UL <<< 63 = 0UL` divide-by-zero and
    oversized allocations). Guarded `Gfx9.runQueue`, `kiqPending`, and `qBusy`
    on `size >= 16UL`.
  - Extended `testVegaWraparoundRegressions` (both `raven` and `picasso`) to
    cover `Ih4.Post` `ringBase = 0UL`, `Sdma4` invalid `RB_SIZE` shifts
    `{0, 3, 21, 30, 31}` / min valid `4` / `writeRptr` `wbAddr = 0`, and
    `Gfx9` `CP_RB0_CNTL` / `CP_HQD_PQ_CONTROL` invalid shifts
    `{0, 2, 20, 62, 63}` / min valid `3`.
- **MEC HQD simultaneous fault & `MAP_QUEUES`/`CP_HQD_ACTIVE` single-fault
  wptr-poll fix (`models/amd/Core/Navi22.fs`, `models/amd/Tests/Program.fs`)**:
  - Fixed a double-fault bug where both `mapHqdQueue` and the MMIO
    `CP_HQD_ACTIVE` handler eagerly called `pollHqdWptr q true` and then
    immediately triggered `runMec ()` / `runHqdQueue q`, which called
    `pollHqdWptr q false` again on the same unmapped `wptrAddr` before
    executing (emitting 2 faults / `MORE_FAULTS = 1`). Both paths now defer
    the initial poll to `runHqdQueue` by setting `q.PollForce <- true` (when
    no buffered doorbell was consumed and `effectivePoll <> 0UL`), matching
    `CP_RB_ACTIVE` and `SDMA0_GFX_RB_CNTL`.
  - Fixed a second double-run/double-fault bug in `runMec ()` where a queue
    mapped by KIQ during the snapshot loop was run once by the snapshot loop
    and a second time when draining `mecPendingKick`; `runMec ()` now runs KIQ
    queues first, then drains `mecPendingKick`, and skips any queue already
    run in the same pass via a local `HashSet<int>`.
  - Added `testNavi22MecSimultaneousFaultAndMapWptrFault` covering:
    - MEC HQD (VMID 4) simultaneous IB packet fault + unmapped
      `CP_HQD_PQ_RPTR_REPORT_ADDR` in both retry mode (IH1) and
      `CRASH_ON_RETRY = 1` (IH0), plus remap + TLB invalidate recovery.
    - `MAP_QUEUES` re-map and MMIO `CP_HQD_ACTIVE` re-activation with unmapped
      `wptrAddr` verifying **exactly 1 IV** (`MORE_FAULTS = 0`, KIQ unfaulted),
      both with `CRASH_ON_RETRY = 0` and `1`, `PollForce` recovery after
      mapping `wptrAddr`, and buffered posted doorbell + unmapped `wptrAddr`.

Wave 18 extends `models/amd/Core/Sdma4.fs`, `models/amd/Core/Gfx9.fs`,
`models/amd/Core/Navi22.fs`, `models/amd/Tests/Program.fs` and `models/amd/DERIVED.md`
while keeping the default 3-arg `Navi22` constructor and `--chip navi22`
invocation cold:
- **`Sdma4.fetchRing` & `Gfx9.runQueue` `ReadBytes` fault propagation
  (`models/amd/Core/Sdma4.fs`, `models/amd/Core/Gfx9.fs`)**:
  - `Sdma4.fetchRing` now returns `uint32[] option`, short-circuits empty rings
    (`avail = 0`), and checks both `firstOk` and wrapped `wrapOk`
    `view.ReadBytes` return values. On failure it emits
    `HWLINT sdma_ring_fault` (reporting the faulting address `baseA + rp` or
    wrapped `baseA`) without advancing `rptr`, calling `writeRptr`, or
    executing zero-filled/stale bytes; `Sdma4.run` latches `faulted <- true`
    (exposed via `Faulted`, cleared on recovery/base write/`Reset()`) and
    returns `Idle`.
  - `Gfx9.runQueue` now checks both `firstOk` and wrapped `wrapOk`
    `view.ReadBytes` return values. On failure it latches `q.Faulted <- true`
    (exposed via `GfxFaulted` and `HqdFaulted(me, pipe, queue)`, cleared on
    recovery/activation/unmap/base write/`Reset()`), emits
    `HWLINT cp_ring_fault` keyed by queue name, leaves `q.Rptr` unchanged,
    skips `reportRptr`, executes zero packets, and returns `Idle`.
  - Added `testVegaRingFetchReadFaults` (both `raven` and `picasso`) covering
    first-piece fault, recovery, wrapped second-piece fault (verifying the
    valid first piece is not executed), HQD first-piece fault + doorbell
    recovery, `HWLINT` emission, hub fault latch, busy status, and `Reset()`.
- **4 MiB upper-bound parity in `Navi22.{sdmaRbSize,cpRbSizeDw}`
  (`models/amd/Core/Navi22.fs`)**:
  - Clamped `Navi22.sdmaRbSize` to `[4..20]` (`[64 B, 4 MiB]`, returning `0UL`
    outside range; parity with `Sdma4.rbSizeBytes`) and `Navi22.cpRbSizeDw` to
    `[3..19]` (`[16 dw (64 B), 0x100000 dw (4 MiB)]`, returning `0UL` outside
    range; parity with `Gfx9.sizeDwOf` and `maxHqdRingDw`). Updated
    `SDMA0_STATUS_REG` reads (inst 0/1) to report idle when `size < 64UL`
    (matching `Sdma4`).
  - Audited all neighboring `readMcBytes`/`readMcBytesV` calls in `Navi22.fs`
    (SDMA/CP/MEC ring fetches, `SDMA_OP_INDIRECT`, `PACKET3_INDIRECT_BUFFER`,
    `MAP_QUEUES` MQD fetch, `DMA_DATA`, `SDMA` copy, and PSP ring/cmd reads);
    all already check their bool return values.
  - Added `testNavi22RbSizeBounds` covering invalid shifts, min valid, and
    4 MiB max valid bounds for `SDMA0`, `SDMA1`, and `CP_RB0_CNTL`.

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
