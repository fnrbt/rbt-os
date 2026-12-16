# Vega APU inventory: Raven/Picasso and Renoir/Cezanne

Track AP, 2026-12-16. Covers what the fakeamd model has to present so that Linux
amdgpu accepts it: IP blocks and versions, the firmware blobs Linux loads, and a
recommendation per blob under the firmware policy (high-level emulation by default).

**Sources.** Upstream Linux v7.0 (`028ef9c`, sparse clone of drivers/gpu/drm/amd,
the same tag the other tracks use for the 7.0.0-48-generic guest; Ubuntu patches
not checked). Firmware: the host's `/lib/firmware/amdgpu/*.bin.zst` (linux-firmware
as shipped 2025-06-25), decompressed and parsed with a small header parser.
`modinfo -F firmware amdgpu` on the guest kernel lists every blob named below.

**Confidence markers.** **[src]** = read in the v7.0 source. **[fw]** = parsed from the
host blob. **[inf]** = inferred from source switches, not stated anywhere directly.
**[unv]** = not verified; treat it as a guess.

## 1. Chips, PCI IDs, how Linux tells them apart

| Name | PCI id | asic_type | apu_flags | Decided by |
|---|---|---|---|---|
| Raven (Ryzen 2000 mobile) | 1002:15dd | CHIP_RAVEN | AMD_APU_IS_RAVEN | device id [src] |
| Picasso (Ryzen 3000 mobile) | 1002:15d8 | CHIP_RAVEN | AMD_APU_IS_PICASSO | device id [src] |
| Raven2 (Dali/Pollock) | 1002:15d8 or 15dd | CHIP_RAVEN | +AMD_APU_IS_RAVEN2 | `rev_id >= 8`, where rev_id = RCC_DEV0_EPF0_STRAP0.STRAP_ATI_REV_ID (NBIO MMIO, **not** PCI config revision) [src soc15.c] |
| Renoir / Lucienne (Ryzen 4000 / 5x00U Zen2) | 1002:1636, 1002:164c | CHIP_RENOIR | AMD_APU_IS_RENOIR | device id [src] |
| Cezanne = "green_sardine" (Ryzen 5000 mobile) | 1002:1638 | CHIP_RENOIR | AMD_APU_IS_GREEN_SARDINE | any non-1636/164c id [src] |
| Barcelo | 1002:15e7 | CHIP_RENOIR | GREEN_SARDINE | (out of scope) [src] |

Corrections to the brief: Cezanne is 1638 (right). Picasso is **gfx902 too** (GC 9.1.0);
gfx909 is Raven2 (GC 9.2.2), not Picasso. Renoir and Cezanne are both GC 9.3.0 (gfx90c).
Renoir's PSP is MP0 **11.0.3** (handled by psp_v12_0), Cezanne's is MP0 12.0.1. Renoir's
SMU is MP1 12.0.0, Cezanne's 12.0.1. Recommended model targets: Raven 15dd (or Picasso
15d8 with STRAP rev_id < 8) and Cezanne 1638 (current linux-firmware names, gets the
newer blobs), with Renoir 1636 as a data variant.

Other things Linux keys on:
- `external_rev_id` (used by DC for ASICREV_IS_*): Raven = rev_id+0x01 (rev_id 1: +0x20),
  Picasso = rev_id+0x41, Raven2 = rev_id+0x79, Renoir = rev_id+0x91, Cezanne = rev_id+0xa1 [src soc15.c].
  It decides DMCU loading on Raven (below) and green_sardine vs renoir DMCUB.
- Picasso AM4 desktop parts are PCI config revision 0xC8-0xCF or 0xD8-0xDF; those get
  `picasso_rlc_am4.bin`. A laptop (FP5) Picasso must use any other revision [src gfx_v9_0.c].
- Raven1 (not Picasso/Raven2) loads `raven_kicker_rlc.bin` instead of `raven_rlc.bin` when the
  SMU reports version >= 0x41e2b (PPSMC GetSmuVersion). The SMU version the SMU HLE reports
  therefore picks the RLC blob [src].

## 2. IP blocks and versions

### How Linux gets the versions
- **Raven family**: `amdgpu_discovery_set_ip_versions` hardcodes the table in
  amdgpu_discovery.c (CHIP_RAVEN case) and calls `vega10_reg_base_init` for MMIO bases.
  It also reads `{raven,picasso,raven2}_ip_discovery.bin` from /lib/firmware, but only for
  sysfs ("not fatal"). gfx config (SE/CU/RB counts) comes from `*_gpu_info.bin` [src].
  Note: the CHIP_RAVEN case tests AMD_APU_IS_RAVEN2 before soc15_common_early_init sets
  it, so on v7.0 a Raven2 part may be given the Raven1 version table while the firmware
  names come out as raven2_* [inf, from call order; not run]. Not our target, just don't
  copy Raven2 behaviour from a real machine's dmesg blindly.
- **Renoir family**: default path. Linux reads the IP discovery binary from the top of
  VRAM (the discovery TMR in the carve-out / stolen memory) and checks its checksums.
  There is **no renoir_ip_discovery.bin in linux-firmware**, so the model must build a
  discovery binary (binary_header 0x28211407 + "IPDS" table v2/v3, GC_INFO, HARVEST_INFO,
  VCN_INFO, MALL not needed) and place it where `amdgpu_discovery_read_binary_from_vram`
  looks. gfx config comes from its GC_INFO table [src].

### Raven / Picasso (verified from raven_ip_discovery.bin and picasso_ip_discovery.bin [fw], identical except file name; matches the hardcoded table [src])

| HW IP | Version | MMIO base (dwords, seg0 [seg1..]) | Linux block |
|---|---|---|---|
| GC | 9.1.0 (gfx902) | 0x2000, 0xa000 | gfx_v9_0, gfxhub_v1_0, soc15 common (vega10_common) |
| MMHUB | 9.1.0 | 0x1a000 | mmhub_v1_0 (via gmc_v9_0) |
| ATHUB | 9.1.0 | 0xc20 | athub_v1_0 (clockgating) |
| OSSSYS (IH) | 4.1.0 | 0x10a0 | vega10_ih |
| HDP | 4.1.0 | 0xf20 | hdp_v4_0 |
| SDMA0 | 4.1.0 (1 instance) | 0x1260 | sdma_v4_0 |
| NBIO (NBIF) | 7.0.0 | 0x0, 0x14, 0xd20, 0x10400 | nbio_v7_0 |
| DF | 2.1.0 | 0x7000 | df_v1_7 |
| UMC | 7.0.0 (num_umc=2) | (not in discovery bin) | no umc funcs (no RAS) |
| MP0 (PSP) | 10.0.0 | 0x16000 | psp_v10_0 |
| MP1 (SMU) | 10.0.0 | 0x16000 | pp_smu_ip_block = powerplay smu10_hwmgr/smu10_smumgr (legacy powerplay, not swsmu) |
| THM | 10.0.0 | 0x16600 | (used by powerplay for temps) |
| SMUIO | 10.0.0 | 0x16800 | smuio_v9_0 |
| PWR | 10.0.0 | 0x16a00 | (discovery only) |
| CLKA x5 | 10.0.0 | 0x16c00, 0x16e00, 0x17000, 0x17200, 0x17e00 | DC clock manager (rv1_clk_mgr) |
| DMU / DCE_HWIP | 1.0.0 (DCN 1.0) | 0x12, 0xc0, 0x34c0 | dm_ip_block (DC dcn10) |
| UVD_HWIP (VCN) | 1.0.0 | 0x7800, 0x7e00 | vcn_v1_0 (dec, enc, jpeg rings) |
| ISP | 2.0.0 | n/a | no Linux block (isp_v4_1_x only) |

gpu_info (raven = picasso) [fw]: 1 SE, 1 SH/SE, 11 CU/SH (fused down per SKU via
CC_GC_SHADER_ARRAY_CONFIG/harvest regs [unv for the exact Raven register]), 2 RB/SE,
4 TCC, 256 GPRs, wave64, 10 waves/SIMD, 32 scratch slots/CU, 64 KB LDS.
Raven2 gpu_info: 3 CU/SH, 1 RB/SE, 2 TCC.

### Renoir / Cezanne (versions [src]/[inf]; bases from include/renoir_ip_offset.h [src])

| HW IP | Version | MMIO base seg0 | Linux block | Confidence |
|---|---|---|---|---|
| GC | 9.3.0 (gfx90c) | 0x2000 | gfx_v9_0 | [src] (only GC 9.3.0 maps to renoir/green_sardine names) |
| SDMA0 | 4.1.2 (1 instance) | 0x1260 | sdma_v4_0 | [src] (only 4.1.2 maps to renoir_sdma/green_sardine_sdma) |
| UVD_HWIP (VCN) | 2.2.0 | 0x7800 | vcn_v2_0 + jpeg_v2_0 | [src] |
| DCE_HWIP (DCN) | 2.1.0 | 0x12 | dm_ip_block (dcn21) + DMCUB | [src] |
| MP0 (PSP) | Renoir 11.0.3, Cezanne 12.0.1 | 0x16000 | psp_v12_0 | [src] (ucode prefix: 11.0.3 -> "renoir", 12.0.1 -> "green_sardine") |
| MP1 (SMU) | Renoir 12.0.0, Cezanne 12.0.1 | 0x16200 | swsmu smu_v12_0 / renoir_ppt | [src] (renoir_ppt.c tests both) |
| NBIO | 7.0.1 or 7.0.0 | 0x0 | nbio_v7_0 | [inf] |
| OSSSYS (IH) | 4.1.x or 4.3.0 | 0x10a0 | vega10_ih | [inf] (4.3.0 is in the vega10_ih list with no other user) |
| HDP | 4.1.2 | 0xf20 | hdp_v4_0 | [inf] (4.1.2 is listed with no other user) |
| MMHUB / ATHUB | 9.3.0? / ? | 0x1a000 / 0xc20 | mmhub_v1_0 (default case) | [unv] |
| DF | 3.5.x? | 0x7000 | df_v1_7 if 2.1.x/3.5.1/3.5.2 | [unv] |
| UMC | ? | 0x14000 | none needed | [unv] |
| THM / SMUIO | ? / 11.0.x? | 0x16600 / 0x16800 | smuio funcs | [unv] |
| ISP | ? | 0x18000 | none | [unv] |
| CLK | (DC clk_mgr rn) | 0x16c00 | dcn21 clk_mgr | [src for base] |

Renoir gfx config (CU count etc.) comes from the discovery GC_INFO table; real parts
are 1 SE, up to 8 CUs (Vega 8) [unv]. **Action for AV**: the [unv]/[inf] rows decide only
which Linux function table gets used; pick values inside the ranges shown, and replace
them with a real Renoir/Cezanne `ip_discovery` dump (`/sys/kernel/debug/dri/0/amdgpu_discovery`
or sysfs `ip_discovery/`) if one turns up.

### IP block order Linux builds (both families, PSP load type)
common -> gmc_v9_0 -> vega10_ih -> psp -> smu (pp_smu on Raven, smu_v12_0 on Renoir) ->
dm -> gfx_v9_0 -> sdma_v4_0 -> vcn (+jpeg on Renoir). With `amdgpu.fw_load_type=0`
(DIRECT), the smu block moves after sdma and the PSP block is skipped [src].

## 3. Firmware blobs Linux loads

Every blob below (except gpu_info / ip_discovery) carries, after the 0x100-byte amdgpu
header, a 0x100-byte **AMD PSP header**: `$PS1` magic (or version word 2), signed=1,
encrypted=0, compressed=0, key fingerprint 8253ac00de4e... for CP/RLC/SDMA,
cc7d248a7446... for ASD/TA, beb80567 / c37290c3 for VCN, a5dfda8e for DMCU, ebdf140a for
DMCUB [fw]. Field meanings follow the PSPTool layout of the PSP header [unv]. So:
**all are signed and checked by the PSP; none is flagged encrypted**. VCN and DMCUB
payloads have entropy ~7 bits/byte (dense or packed, possibly encrypted despite the
flag [unv]); CP/RLC/SDMA payloads are 3.5-5.9 bits/byte (plain code).

Load path: default `fw_load_type` = PSP. Linux puts each ucode in a GTT/VRAM BO and
sends a GFX_CMD_ID_LOAD_IP_FW command (with the ucode type) on the PSP KM ring; the PSP
verifies and places it. Linux never jumps to firmware itself. The model sees: ring
create through MP0 C2PMSG_64/69/70/71, ring write pointer in C2PMSG_67, commands as
psp_gfx_cmd_resp frames in the ring buffer, fence write-back [src psp_v10_0.c / psp_v12_0.c / amdgpu_psp.c].

Version numbers below are the amdgpu header `ucode_version` [fw]. Linux checks some of them
(gfxoff needs RLC >= 531 on Raven1 unless kicker; enlarged doorbell range on GC 9.3.0
needs ME >= 0xa5 and feature >= 52; cp_fw_write_wait depends on ME/MEC versions) — the
model doesn't need to fake these, they come from the files.

### Raven 15dd / Picasso 15d8 (Raven2 analogous)

| Blob | Microcontroller | Core ISA | Linux interface | Version (raven / picasso) | Recommendation |
|---|---|---|---|---|---|
| `{raven,picasso}_gpu_info.bin` | none (data) | - | parsed by amdgpu | 1 | n/a: host file, read by Linux |
| `{raven,picasso}_ip_discovery.bin` | none (data) | - | parsed for sysfs | v1.0 / IPDS v2 | n/a |
| `_asd.bin` | PSP (MP0) trusted app "ASD" | ARM (PSP is an ARM Cortex-A5 class core [unv]) | PSP ring GFX_CMD_ID_LOAD_ASD, then ASD session | 0x210000e7 / 0x210000ed | **HLE**: accept load, return session id. Not runnable: needs AMD's PSP trusted OS (in SBIOS, not in linux-firmware) |
| `_ta.bin` | PSP TAs (HDCP, DTM, securedisplay on Raven pkg) | ARM [unv] | LOAD_TA + INVOKE_CMD on the PSP ring; HDCP/DTM used by DC | 0x210000e7 / 0x210000ec | **HLE**: load OK; DTM/HDCP commands return success/"not supported" as real TA would when no HDCP sink. Same reason as ASD |
| `_pfp.bin` | CP prefetch parser (gfx) | AMD F32 microengine (proprietary) | PSP LOAD_IP_FW (CP_PFP); then gfx ring / PM4 | 0xc3 | **HLE** (PM4 packet semantics) |
| `_me.bin` | CP micro engine | F32 | as above (CP_ME) | 0xa7 | **HLE** |
| `_ce.bin` | CP constant engine | F32 | as above (CP_CE) | 0x50 | **HLE** (CE packets accepted; CE RAM model) |
| `_mec.bin` | CP compute MEC1 (+jump table) | F32 | LOAD_IP_FW CP_MEC1 / CP_MEC1_JT; KIQ, HIQ, compute queues via MQD | 0x1d8 | **HLE** (MQD/HQD semantics, KIQ MAP_QUEUES) |
| `_mec2.bin` | CP MEC2 | F32 | CP_MEC2 / CP_MEC2_JT | 0x1d8 | **HLE** (same engine as MEC1) |
| `_rlc.bin` (rlc v2.1 header) | RLC_G + save/restore lists (RLC_RESTORE_LIST_CNTL/GPM/SRM) | F32 | LOAD_IP_FW for RLC_G and the 3 restore lists; RLC regs (RLC_CNTL, safe mode, gfxoff handshake with SMU) | raven 0x213, picasso 0x6f | **HLE** (safe-mode handshake, CGPG/gfxoff states, SRM) |
| `raven_kicker_rlc.bin` | RLC (Raven1, SMU >= 0x41e2b) | F32 | as above | 0x6f | **HLE**; reached only if the SMU HLE reports >= 0x41e2b |
| `picasso_rlc_am4.bin` | RLC (Picasso AM4 desktop) | F32 | as above | 0x227 | not for a laptop model |
| `_sdma.bin` | SDMA0 engine | F32 | LOAD_IP_FW SDMA0; SDMA ring/IB packets, doorbells | 0xa9 | **HLE** (SDMA packet semantics) |
| `_vcn.bin` | VCN 1.0 VCPU (decode/encode/JPEG) | unknown proprietary [unv] | LOAD_IP_FW VCN (cached in VRAM, VCPU boot regs), then dec/enc/jpeg rings; ring tests + IB tests (decode create/destroy msg) | 0x0310f000 | **HLE** for ring/IB tests first; real decode later only if wanted |
| `raven_dmcu.bin` | DMCU (PSR, ABM backlight) | unknown proprietary [unv] | PSP LOAD_IP_FW DMCU_ERAM + DMCU_INTV; then DMCU mailbox regs (MASTER_COMM_*) from DC | 0x1 | **HLE**; **loaded only on Picasso and Raven2** (external_rev_id test), not on Raven1; missing file is not fatal |
| SMU firmware | MP1 | unknown [unv] | **not loaded by Linux**: SBIOS loads it. Linux uses the MP1 mailbox (msg C2PMSG_66, arg C2PMSG_82, resp C2PMSG_90) and transfers tables (WMTABLE, CLOCKTABLE) by TransferTableSmu2Dram/Dram2Smu | n/a | **HLE** (message handler + tables); version reported via GetSmuVersion |
| PSP sOS / bootloader | MP0 | ARM [unv] | not loaded by Linux on APUs (SBIOS); Linux only sees the ring | n/a | **HLE** |

### Renoir 1636 / Cezanne 1638

| Blob (renoir_* / green_sardine_*) | Microcontroller | Core ISA | Linux interface | Version (renoir / cezanne) | Recommendation |
|---|---|---|---|---|---|
| ip discovery | none; **in VRAM, built by model** | - | read from VRAM top + checksum | - | model-generated |
| `_asd.bin` | PSP TA ASD | ARM [unv] | as Raven | 0x21000109 both | **HLE** |
| `_ta.bin` | PSP TAs (HDCP, DTM; securedisplay only on Renoir) | ARM [unv] | as Raven | 0 / 0 (version in TA sub-headers) | **HLE** |
| `_pfp.bin` | CP PFP | F32 | as Raven | 0xc5 / 0xc5 | **HLE** |
| `_me.bin` | CP ME | F32 | as Raven | 0xa7 / 0xa7 | **HLE** |
| `_ce.bin` | CP CE | F32 | as Raven | 0x50 / 0x50 | **HLE** |
| `_mec.bin` | CP MEC1 (MEC2 runs the same image) | F32 | as Raven | 0x1e2 / 0x1e2 | **HLE** |
| `green_sardine_mec2.bin` | - | - | listed by MODULE_FIRMWARE but **not loaded** (GC 9.3.0 skips the mec2 file, MEC2 reuses MEC1 fw version) [src] | 0x1e2 | n/a |
| `_rlc.bin` (v2.1) | RLC + restore lists | F32 | as Raven | 0x3c / 0x3c | **HLE** |
| `_sdma.bin` | SDMA0 4.1.2 | F32 | as Raven | 0x28 / 0x28 | **HLE** |
| `_vcn.bin` | VCN 2.2 VCPU + JPEG | unknown [unv] | PSP load, then VCN 2.0 dec/enc rings + JPEG 2.0 ring (DPG mode possible) | 0x08118009 | **HLE** |
| `_dmcub.bin` | DMCUB (display microcontroller B) | unknown [unv] | inst_const via PSP LOAD_IP_FW DMCUB (with 0x100 PSP header/footer), bss/data copied by Linux into the DMUB FB windows; then DMUB inbox/outbox rings in FB + DMCUB_SCRATCH regs (dmub_dcn21 hw funcs) | 0x0101002b | **HLE** (DMUB command ring: boot status scratch, inbox1 commands, outbox); AD's scope |
| SMU fw | MP1 (SMU12) | unknown [unv] | not loaded by Linux; swsmu mailbox C2PMSG_66/82/90; tables WATERMARKS, DPMCLOCKS, SMU_METRICS | n/a | **HLE** |

No blob here is a candidate for low-level emulation under the policy: the CP/RLC/SDMA
engines are AMD's proprietary F32 ISA; VCN/DMCU/DMCUB/SMU cores are undocumented [unv];
the only standard-ISA firmware (ASD/TA, ARM PSP trusted apps) is not encrypted per its
header but needs AMD's PSP trusted OS, which linux-firmware does not ship for these
APUs, so running it has no payoff. Proposal for main: **HLE for all**; never commit
any blob; read the host's copies read-only like the Intel GuC/HuC/DMC files.

## 4. Firmware Linux does not load but the model still has to answer for
- **VBIOS** (atomfirmware): APU path (`amdgpu_get_bios_apu`) tries the ACPI **VFCT** table first, then the
  VRAM BAR copy, the ROM BAR, then the platform ROM (no ATRM on APUs) [src amdgpu_bios.c]. AV builds the image; AP
  carries it in VFCT with P's ACPI (VFCT binds bus/dev/fn + vendor/device).
- **SMU (MP1) state shared with the platform**: the same SMU also answers the
  **amd_pmc** mailbox (FCH-side, s2idle, residency counters) which AP models. On real
  hardware it's one firmware with two mailboxes; the AV SMU HLE and AP's PMC HLE should
  share one SMU-version/feature state so the GPU and PMC views agree.

## 5. Other functions in the same APU (PCI, for the laptop model; ids from pci.ids [fw-like, unv vs hardware])

| Function | Raven/Picasso | Renoir/Cezanne | Linux driver |
|---|---|---|---|
| Internal GPP bridge to bus A (iGPU bus) | 1022:15db (dev 08.1) | 1022:1635 (08.1) | pcieport |
| iGPU | 1002:15dd / 15d8 (bus:00.0) | 1002:1636 / 1638 (bus:00.0) | amdgpu |
| HDMI/DP audio | 1002:15de (bus:00.1) | 1002:1637 (bus:00.1) | snd_hda_intel |
| PSP/CCP | 1022:15df (bus:00.2) | 1022:15df (bus:00.2) | ccp |
| xHCI | 1022:15e0, 15e1 | 1022:1639 x2 | xhci_pci |
| Audio coprocessor (ACP, DMIC) | 1022:15e2 | 1022:15e2 | snd_acp3x / snd_rn_pci_acp3x |
| HD audio (codec) | 1022:15e3 | 1022:15e3 | snd_hda_intel |
| Sensor Fusion Hub | 1022:15e4 | 1022:15e4 | amd_sfh |
| FCH SMBus / LPC | 1022:790b / 790e | 1022:790b / 790e | i2c_piix4 / lpc |

Function numbers on the iGPU bus are typical, not guaranteed [unv].

## 6. Guest kernel config relevant to this platform
`CONFIG_DRM_AMD_DC=y`, `CONFIG_HSA_AMD=y`, `CONFIG_DRM_AMD_ISP=y` (no driver for ISP 2.0),
`CONFIG_PINCTRL_AMD=y`, `CONFIG_I2C_DESIGNWARE_PLATFORM=y`, `CONFIG_AMD_PMC=m`,
`CONFIG_X86_AMD_PSTATE=y`, `CONFIG_AMD_SFH_HID=m`, `CONFIG_CRYPTO_DEV_CCP_DD=m`
(from /boot/config-7.0.0-48-generic).

## 7. Open items
- Real Renoir/Cezanne discovery dump to replace the [inf]/[unv] rows.
- The PSP header field meanings (encrypted/signed flags) come from the public PSPTool
  layout, not from AMD documentation.
- Microcontroller core ISAs for VCN, DMCU, DMCUB and the SMU are not public; nothing in
  the Linux source names them.
