# fakegpu: values not taken from real hardware

Values the model serves that do not come from a real-hardware capture of
the part, or from a firmware image or driver source that fixes them. Each
entry names its source and what would confirm it. When one is confirmed,
replace the value and move the entry to "Confirmed".

## Power management (track G2)

| Value | Where | Status | Source | What would confirm it |
|---|---|---|---|---|
| MTL display memory latencies, levels 0..5 = 2, 19, 28, 32, 63, 77 us (MTL_LATENCY_LP0_LP1..LP4_LP5, 0x45780..0x45788) | `Core/Platform.fs` `mtl.WmLatencyUs`, served by `Core/PowerMgmt.fs` | **Unverified, from earlier Gen12 parts** | Gen12-class LP latencies in public i915 logs ("Gen9 Plane WM1 latency 19", "WM5 latency 77", drm/intel#2853). No MTL capture was reachable. | An MTL `i915_pri_wm_latency` debugfs dump (or a drm.debug boot log with the "WMn latency" lines), or an `intel_reg read 0x45780 0x45784 0x45788 0x4578c` capture on MTL. The gpupm hook already checks that `i915_pri_wm_latency` reads back exactly what the model serves, so swapping in real values is a data-only change. |
| MTL_LATENCY_SAGV (0x4578C) = 0 | `Core/PowerMgmt.fs` (not served: reads 0) | Unverified | With one QGV point, SAGV is not controlled (intel_bw.c), so i915 does not use it for watermarks. | Same capture as above. |
| ADL-S / ADL-P display memory latencies through pcode GEN9_PCODE_READ_MEM_LATENCY = 0 (i915 then adds the 3 us read latency to level 0 only and disables levels 1+) | `Core/Display.fs` pcode handler | **Known gap**: real parts report nonzero levels | Model default, not hardware. | An ADL `i915_pri_wm_latency` dump; then answer pcode command 0x06 with those values. |
| PM Demand: the Punit acks a request at once (REQ_ENABLE and DCPR_STATUS_1 INFLIGHT clear on the write, DE_MISC bit 3) | `Core/PowerMgmt.fs` | Derived | i915 intel_pmdemand.c only bounds it (10 ms). Real ack latency is unknown. | A trace of REQUEST(1) bit 31 polling on MTL. |
| xelpdp AUX power: POWER_STATUS (bit 18) follows POWER_REQUEST (bit 19) at once | `Core/PowerMgmt.fs` | Derived | i915 sleeps a fixed 600 us and then reads the status (intel_display_power_well.c). Any latency below that is invisible to the driver. | An MTL register trace around an AUX power request. |
| DC5/DC6 entry 200 us after the idle conditions hold | `Core/PowerMgmt.fs` DC_ENTRY_NS | Estimate | DMC idle detection plus PG1 save. i915 does not time it. | DMC debug counters sampled at a known idle start on real ADL. |
