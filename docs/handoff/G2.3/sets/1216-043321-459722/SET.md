# Wave set G2.3/1216-043321-459722

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:33:21
- base baseline: ad9f53c5ce699508
- --after: B7 G2.2
- files: 11 changed

## Description

G2 MTL stage 2 power blocks (after B7, MTL descriptor; split agreed with B). (1) PM Demand (display 14, intel_pmdemand.c): a REQ_ENABLE write to XELPDP_INITIATE_PMDEMAND_REQUEST(1) 0x45234 is acked by the Punit at once (REQ_ENABLE and GEN12_DCPR_STATUS_1 INFLIGHT clear, DE_MISC IIR bit 3 PMDEMAND_RSP if unmasked); lint pmdemand_qgv_index. (2) xelpdp AUX power wells: DP_AUX_CH_CTL POWER_STATUS (18) follows POWER_REQUEST (19) on AUX A/B/USBC1-4 (0x64010, 0x64110, 0x16F210..0x16F810). (3) Memory info over MMIO (Desc.MemInfoMmio): MTL_MEM_SS_INFO_GLOBAL 0x45700 and QGV points 0x45710+8n (8 points max), read-only. (4) Watermark latencies MTL_LATENCY_LP0_LP1..LP4_LP5 0x45780..0x45788 from a new descriptor field Platform.WmLatencyUs (B, owner of Platform.fs, approved the field + the mtl value). The MTL values 2/19/28/32/63/77 us are UNVERIFIED, from earlier Gen12 parts (no MTL capture reachable); listed in new fakegpu/DERIVED.md with what would confirm them. gpupm guest dumps i915_pri_wm_latency and check.py requires it to equal the served values after i915's adjust_wm_latency (model logs 'i915 wm latency served'). (5) DMC debug counters at DG1_DMC_DEBUG_DC5_COUNT/DEBUG3 0x134154/0x13415C for display>=14 or dgfx (mtl_dmc.bin program/MMIO windows parsed: same as ADL-P, storage unchanged). (6) XelpdpWells treated like XelpdWells (PW_A..D idx 5..8) in PowerMgmt DC/pipe-well logic, Lint power-well check and the SKL_FUSE_STATUS init. Core test testMtlPm. Selftest (on the pre-rebase B chain; my files are identical on the rebased one): core tests 0 failed, gpupm ADL-P PSR2 PASS.

## Claims (tests)

    P=$(tools/build/b path coretests | tail -1); dotnet "$P" 2>&1 | tail -3 | tee /dev/stderr | grep -q " 0 failed"
    harness/multi/multi.sh --mode linux gpupm:platform=adl-p,seed=laptop_edp_1920x1080,psr=psr2

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
