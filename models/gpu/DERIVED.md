# fakegpu: values not taken from real hardware

Values the model serves that do not come from a real-hardware capture of
the part, or from a firmware image or driver source that fixes them. Each
entry names its source and what would confirm it. When one is confirmed,
replace the value and move the entry to "Confirmed".

## Power management (track G2)

| Value | Where | Status | Source | What would confirm it |
|---|---|---|---|---|
| TGL, RPL-P, DG2 G11 memory latencies | `Core/Platform.fs` | Same family, different SKU | TGL-U 9a78, RPL-U a7ac and DG2 G10/G12 below. The 9a49 GT2 model uses six DSS, not the three of the 9a78. | `original WM` and `original SAGV block time` lines from the exact SKU. |
| RPL-S raw memory latencies | `Core/Platform.fs` | Derived | [bat-rpls-2, A780](https://intel-gfx-ci.01.org/tree/linus/linus-v6.3-rc2/bat-rpls-2/igt@i915_module_load@load.html) reports adjusted values 3,22,33,33,33,48,101,147 us. Subtract the 3 us read latency. | A newer i915 `original WM` dump. |
| PM Demand: the Punit acks a request at once (REQ_ENABLE and DCPR_STATUS_1 INFLIGHT clear on the write, DE_MISC bit 3) | `Core/PowerMgmt.fs` | Derived | i915 intel_pmdemand.c only bounds it (10 ms). Real ack latency is unknown. | A trace of REQUEST(1) bit 31 polling on MTL. |
| xelpdp AUX power: POWER_STATUS (bit 18) follows POWER_REQUEST (bit 19) at once | `Core/PowerMgmt.fs` | Derived | i915 sleeps a fixed 600 us and then reads the status (intel_display_power_well.c). Any latency below that is invisible to the driver. | An MTL register trace around an AUX power request. |
| DC5/DC6 entry 200 us after the idle conditions hold | `Core/PowerMgmt.fs` DC_ENTRY_NS | Estimate | DMC idle detection plus PG1 save. i915 does not time it. | DMC debug counters sampled at a known idle start on real ADL. |

## Confirmed: Intel CI i915 probe readouts

Sources: `igt@i915_module_load@load` on physical boards, drm-tip CI_DRM_19073.
Read **original**, not adjusted, WM latencies and SAGV block time in us.
`not provided` means zero. These are board examples, not universal DRAM
timings. The six-level parts don't report WM6/7; unused bytes read zero.

| Probe | Original WM0..n | SAGV | Xe-LP DSS mask / EUs |
|---|---|---|---|
| [ADL-S 4680, DDR4](https://intel-gfx-ci.01.org/tree/drm-tip/CI_DRM_19073/bat-adls-6/igt@i915_module_load@load.html) | 0 19 30 30 30 45 90 125 | 20 | 03 / 32 |
| [ADL-P 46a6, LPDDR5](https://intel-gfx-ci.01.org/tree/drm-tip/CI_DRM_19073/bat-adlp-11/igt@i915_module_load@load.html) | 0 51 80 99 144 144 | 35 | 3f / 96 |
| [TGL-U 9a78](https://intel-gfx-ci.01.org/tree/drm-tip/CI_DRM_19073/fi-tgl-1115g4/igt@i915_module_load@load.html) | 0 51 51 51 51 70 107 112 | 11 | 07 / 48 |
| [RPL-U a7ac](https://intel-gfx-ci.01.org/tree/drm-tip/CI_DRM_19073/bat-rplp-1/igt@i915_module_load@load.html) | 0 51 80 99 155 155 | 35 | 3f / 96 |
| [DG2 G10](https://intel-gfx-ci.01.org/tree/drm-tip/CI_DRM_19073/bat-dg2-8/igt@i915_module_load@load.html), [G12](https://intel-gfx-ci.01.org/tree/drm-tip/CI_DRM_19073/bat-dg2-14/igt@i915_module_load@load.html) | 0 17 26 30 61 75 121 180 | 10 | — |
| [MTL 7d55, DDR5](https://intel-gfx-ci.01.org/tree/drm-tip/CI_DRM_19073/bat-mtlp-8/igt@i915_module_load@load.html) | 0 85 86 101 102 155 | 10 | — |

Linux [skl_watermark.c](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/i915/display/skl_watermark.c#L3229-L3328)
reads two four-byte PCODE groups (MTL: three MMIO pairs), doubles DG2
latencies, then adds 3 us (MTL: 6 us) for WM0=0. Compare the resulting
`i915_pri_wm_latency` in the native probe or `gpupm`. On Xe-LP the
[GT probe](https://github.com/torvalds/linux/blob/v7.0/drivers/gpu/drm/i915/gt/intel_sseu.c#L254-L294)
reads enabled DSS at 0x913c; `icl_wa_init_mcr` steers to the lowest set bit.
Run `dotnet run --project models/gpu/Core/Tests -- --i915-probe` for the register checks.
