# Meteor Lake (MTL) in the fake Intel GPU model: scope

This doc covers the first post-Gen12 platform. The target part is MTL-U/H, 8086:7D55 "Arc Graphics":
- display 14.00 (XE_LPDP), queried through GMD_ID;
- graphics 12.70 (Xe-LPG) plus media 13.00 on a separate tile.

Each stage is judged by a Linux i915 (v7.0) strict verdict.

The register-level evidence (file:line in i915 v7.0) is in `inventory.md` next to this file.

## What stays data (PlatformDesc and tables)
- **Identity:**
  - PCI ID and production revid.
  - GMD_ID values: display 0x510A0 = 14.00, graphics = 12.70, media = 13.00.
  - GU_CNTL_PROTECTED display-present bit.
  - MMIO size 4 MiB.
- **Ports:** A and B on C10 PHYs, TC1–TC4 on C20 PHYs. There are no combo PHYs and no Dekel PHYs. Add `PortPhy.C10 n` and `C20 n`.
- **Tables:**
  - MTL CDCLK table.
  - Memory info: MEM_SS_INFO_GLOBAL and the QGV points move from pcode to MMIO (0x45700/0x45710); this needs only a small block.
  - Watermark latencies 0x45780.. (MTL_LATENCY_*).
  - DMC blob name and MTL_PIPEDMC_CONTROL.
  - FIA pin assignments C and E.
  - GMBUS pins 9..12, plus the VBT TC children.
- **South display:** MTP south HPD bits.
- **Power wells:** the xelpdp well map. It drops DDI_IO/AUX from PWR_WELL_CTL and reuses PW_2 and PW_A..D.
- **GT:**
  - Forcewake ack addresses (GT ack 0xDFC).
  - The workaround-sticky register lists (xelpg and xelpmp).
  - RP/MP frequency registers.
  - WOPCM pre-locked reset values.
  - PAT index bits in the GGTT/PPGTT PTEs (ignore or mask them).
- **Harness:** boot with the GSC disabled (`i915.gsc_firmware_path=`). HDCP 2.2 then stays off silently; that only logs a gt_notice, not an error.

## What is NOT data: new model blocks
| # | Block | Why it is new | Size | Proposed owner |
|---|---|---|---|---|
| 1 | **CX0 PHY (C10 and C20)**: per-lane M2P/P2M message bus, C10 VDR registers, C20 SRAM with A/B contexts and a toggle | MTL replaces the combo/DKL MMIO PHYs with message-bus PHYs | M+M | B (new `Cx0.fs`) |
| 2 | **Port buffer handshakes**: XELPDP_PORT_BUF_CTL1/2/3 (SOC_PHY_READY, lane reset/powerdown, PHY_IDLE, D2D link) and PORT_CLOCK_CTL request/ack, with the link-training PLL gate | a new port power sequence replaces DDI_BUF_CTL alone | M | B (`Cx0.fs`, `Display.fs`) |
| 3 | **Link drive decoding** from the C10/C20 transmitter settings (the swing tables move into PHY lane registers) | Link.fs decodes combo/DKL rows today | S-M | G1, on top of block 1 |
| 4 | **Type-C, xelpdp flavour**: TCSS power request/state in BUF_CTL1, ownership bit, TCSS_DDI_STATUS ready, no TC-cold, AUX for TC ports at 0x16Fx10 | a third TC flavour (after TGL and ADL-P) | M | B (`Tc.fs`) |
| 5 | **PICA interrupt unit** (0x16FE50..5C), PORT_HOTPLUG_CTL, SDE bit 31 cascade, AUX-done bits | TC hot-plug and AUX completions move out of DE/SDE | M | G1 (`Hpd.fs`, `Irq.fs`), with B for AUX |
| 6 | **PM Demand**: requests 0x45230/4, response through DE_MISC bit 3, DCPR_STATUS_1 | a new display power handshake (10 ms wait, drm_err/WARN if it stalls) | S-M | G2 |
| 7 | **AUX power mirror**: DP_AUX_CH_CTL power request bit 19 mirrors to status bit 18 | AUX wells leave PWR_WELL_CTL_AUX | S | G2 |
| 8 | **Media GT tile** at +0x380000: a mirror of the GT registers, media forcewake domains, fuses | i915 creates a second intel_gt | L | G3 |
| 9 | **Second GuC instance** (media): its own uC registers, MEDIA_SOFT_SCRATCH/HOST_INTERRUPT, its own CTB; plus GuC TLB invalidation (H2G 0x7000, G2H 0x7001) | Guc.fs is a single instance; TLB invalidation is new on 12.70 | L + S | G3 |
| 10 | **MCR steering semaphore** 0xFD0 (and selector 0xFD4) on both GTs | 100 ms timeout, then gt_err | S | G3 |
| 11 | **GT interrupt routing**: OTHER-class instances 3/6/16, plus CSME/HECI2/MGUC masks | media GuC and GSC interrupts | M | G3 |
| 12 | **12.70 engine table**: ccs0, media engines on the media GT, GSC0 slot, reset domains | new engine set | S-M | G3 |
| 13 | **MI_UPDATE_GTT** in the command streamer | under a hypervisor i915 always updates the GGTT through a BCS0 binder context; Cs.fs halts on this command today, which hangs the first bind | M | G3 (Cs.fs) with B (Ggtt.fs) |
| 14 | **BAR2 = 256 MiB window** backed by stolen memory (DSM at +8M; size from GGC 0x108040) | i915 asserts on any other BAR2 size | M | B (`MemTarget.fs`/aperture) |
| 15 | GSC emulation (GSC CS, HECI1 FWSTS, MKHI, a MEI GSC-proxy device) | needed only for HDCP 2.2 and full HuC authentication | L+ | deferred, not on the critical path |

## Stages (each judged by Linux strict)
1. **Descriptor and identity, GT only** (`i915.disable_display=1`, GSC off). Blocks 8–13, plus the BAR2 stolen window and PAT handling. i915 must probe both GTs, load both GuCs, pass the workaround readbacks, and bind the GGTT through the binder without errors.
2. **Display core with no outputs connected**:
   - xelpdp wells, PM Demand, AUX power mirror;
   - CDCLK, memory info/QGV through MMIO, DMC;
   - PICA interrupts with HPD silent.
   i915 must load the display and keep dmesg clean.
3. **eDP on port A (C10)**: blocks 1, 2 and 3 for C10. Panel lit, link trained, backlight works.
4. **External DP on TC1 (C20, DP-alt)**: block 1 for C20, plus blocks 4 and 5. Hot-plug through PICA.
5. **Optional**: TBT-alt, legacy TC, HDMI on C10/C20, PSR2. Then GSC (block 15) if HDCP 2.2 or full HuC authentication is wanted.

## Open points to agree on
- **G1:** owns Link drive decoding (block 3) and PICA hot-plug (block 5); B provides the C10/C20 transmitter register access that block 3 reads.
- **G2:** owns PM Demand and the AUX power mirror (blocks 6–7) and the DMC pipe control; B adds the descriptor fields for the well map.
- **G3:** owns blocks 8–13 (media GT, second GuC, MCR, interrupts, engines, MI_UPDATE_GTT). B owns BAR2/stolen and PAT in the PTEs.
- **Guest firmware:** check that the guest image ships `mtl_dmc.bin`, `mtl_guc_70.bin` and `mtl_huc_gsc.bin`. A missing GuC blob is a probe error, which fails strict.
- **Unconfirmed log levels** (still open in inventory.md): HuC when it is only partially authenticated with the GSC off, and a missing `mtl_dmc.bin`.
