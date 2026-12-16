# Wave set G6/1216-042620-331415

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:26:20
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 18 changed

## Description

G6 DG2 / Arc (a)+(b): a second GPU, the Intel Arc A380 (8086:56A5, DG2-G11; --platform dg2 [--dg2-sku g11|g12|g10] [--lmem-gb N] [--rebar on|off]). i915 on 7.0.0-48 probes it strict-clean: LMEM (local0 + stolen-local, flat-CCS carve-out), PCODE, WOPCM, per-SKU fuses, SPI/OROM VBT, GuC 70 submission/SLPC/RC (the real dg2_guc_70.bin has a 0xE1 CSS header, now accepted), HuC through GSC, all DG2 engines (ccs present per fuse), and an HDMI modeset on DDI B (--ext-sink hdmi:WxH; SNPS MPLLB lock, REF_CONTROL reset value [DERIVED]). New files: Core/Dg2.fs (MMIO handler, LMEM backing/router), Core/Dg2Display.fs (TRANS_CLK_SEL -> PHY PLL pixel clock: no vblanks without it, HWLINT pipe_no_pixel_clock/trans_clk_sel_mismatch; CDCLK derived from DE PLL/CD2X/squash waveform, FIFO underrun + HWLINT cdclk_too_low; timing restarts at clock-on, no vblank burst), Core/CmdTableXeHp.fs (gen125.xml). Flat CCS: XY_CTRL_SURF_COPY_BLT (data uncompressed, CCS bytes tracked; raw encoding is a declared gap). Native: draft-9 LMEM/REBAR exports (inert until Q4); the DG2 PCI revision override sits in NativeHost (HostOptions.parse untouched, no overlap with B5). Everything is IsDgfx-gated; ADL unchanged. Shared-file hunks: Engine.fs hooks (B acked); Cs.fs XeHp + 0x48 dispatch, Blt.ctrlSurfCopy, Execlists, Guc enginePresent/CSS (G3 acked); Irq DG1 tile intr, Ppgtt WalkXeHp, Platform.dg2, Tests (B acked). Core tests 774/0 (b-built artifact); Linux strict PASS g12 + g11, HWLINT 0. README: DG2 section with SKU/device-id sources.
REMOVES B:Platform.fs dg2 "G6 completes them" placeholder comment (completed); Ppgtt.fs ps64K comment block (replaced by WalkXeHp, B acked); Tests.fs old DG2 PPGTT checks with tables in system memory (DG2 tables live in LMEM; rewritten, B acked).

## Claims (tests)

    env PLATFORM=dg2 BACKEND_MODE=inqemu EXTRA_MODEL_ARGS="--dg2-sku g12 --ext-sink hdmi:1920x1080" fakegpu/harness/accept_linux.sh
    env PLATFORM=dg2 BACKEND_MODE=inqemu EXTRA_MODEL_ARGS="--ext-sink hdmi:1920x1080" fakegpu/harness/accept_linux.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
