# Wave set G1/1216-101632-1488284

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:16:32
- base baseline: 2493676ece6dc1df
- --after: (none)
- files: 12 changed

## Description

G1 MST: DP Multi-Stream branch device model (sink=mst:MODE+MODE+... ; '-' = empty port, 1..15 ports). New fakegpu/Core/Mst.fs: sideband messaging per DP 1.4 / drm_dp_mst_topology.c (DOWN_REQ/DOWN_REP/UP_REQ regions, chunk headers with CRC4 / body CRC8, SOMT/EOMT reassembly, 48-byte chunks, ESI DOWN_REP_MSG_RDY / UP_REQ_MSG_RDY + IRQ_HPD, ack-driven chunk delivery); LINK_ADDRESS, ENUM_PATH_RESOURCES (PBN from the trained link, <= 2560), ALLOCATE_PAYLOAD (NAK ALLOCATE_FAIL over budget), QUERY_PAYLOAD, CLEAR_PAYLOAD_ID_TABLE, REMOTE_DPCD_READ/WRITE, REMOTE_I2C_READ/WRITE (downstream EDID), POWER_UP/DOWN_PHY; other requests and LCT>1 NAK BAD_PARAM. Branch DPCD: MSTM_CAP, DFP count, GUID, sink count, payload table 0x1C0..0x1C2 / 0x2C0 PAYLOAD_TABLE_UPDATED + ACT_HANDLED, slot table 0x2C1... Source side (TGL+): TRANS_DDI_FUNC_CTL MST mode + VC_PAYLOAD_ALLOC toggles send ACT (DP_TP_STATUS ACT_SENT, W1C), primary transcoder DP_TP_CTL MST mode. Per-vblank judge per MST stream: primary DP_TP_CTL enabled in MST mode, MSTM_CTRL MST_EN, link trained, VC payload slots == TU (TRANS_DATA_M1), VCPI allocated to a port with a monitor, mode in that monitor's EDID (+640x480 DP fail-safe), PBN <= slots*pbn_div; logs 'port N: picture WxH from pipe P (VCPI v, slots s+c)', HWLINT dp_mst_stream after 3 bad frames, dp_mst_payload_overlap. Downstream hotplug: ctl 'mst-unplug N' / 'mst-plug N [MODE]' -> CONNECTION_STATUS_NOTIFY up request (or IRQ_HPD if UP_REQ not enabled); root unplug resets the branch. Link.transcoderOf picks the MST primary. kms hook: new 'mst' scenario (light every DP-N, unplug dock port 2, wait for the connector to go, replug with another mode, light it).
Also a Type-C realism fix found by MST on ADL-P TC1 (Hpd.irqHpd): IRQ_HPD on a DP-alt/TBT port no longer drops the live status for 1 ms. There is no HPD wire on Type-C: the PD Attention VDM carries HPD_State and IRQ_HPD separately and the IOM raises the short pulse with live high; i915 reads TC live status once (intel_tc_port_handles_hpd_glitches) so the 1 ms dip made intel_dp_detect see the port disconnected mid-sideband and tear MST down ("Sending link address failed with -5", ~25% of ADL-P TC1 boots). Native DDI / legacy TC keep the real 1 ms low pulse (i915 polls 4 ms there).
Core tests: testMst (sideband over 16-byte AUX, CRCs, link address, enum path, remote EDID, NAK on empty port, allocate/payload table/ACT, CSN on unplug) + testIrqHpdWire + TC IRQ_HPD checks: 767/767. Claims: ADL-S kms:mst hotplug scenario; ADL-S igt MST list incl. kms_mst@mst-suspend-read-crc (needs rtcwake from G1c); ADL-P Type-C TC1 dock igt list. Gaps: no nested branches (LCT>1), no HDCP over MST (QUERY_STREAM_ENC_STATUS NAK), no DSC over MST, branch state not in dump/seed.

## Claims (tests)

    WORKDIR=fakegpu/runs/wave-G1m-hp-$$ TIMEOUT=700 GUEST_TIMEOUT=560 harness/multi/multi.sh --mode linux --machine q35 kms:mst,sink=mst:2560x1440+1920x1080+1920x1080
    WORKDIR=fakegpu/runs/wave-G1m-s-$$ harness/multi/multi.sh --mode linux --machine q35 igt:kms_mst@mst-suspend-read-crc+kms_dp_link_training@non-uhbr-mst+kms_pipe_crc_basic@read-crc+kms_atomic_transition@modeset-transition,sink=mst:2560x1440+1920x1080+1920x1080
    WORKDIR=fakegpu/runs/wave-G1m-p-$$ harness/multi/multi.sh --mode linux --machine q35 igt:kms_dp_link_training@non-uhbr-mst+kms_pipe_crc_basic@read-crc+kms_atomic_transition@modeset-transition,platform=adl-p,port=tc1,sink=mst:2560x1440+1920x1080+1920x1080

## Selftest of this exact set

PASS 2026-12-16 10:14:05 in selftest-G1-1216-084550

## Latest selftest of this track (may be for an earlier version of the set)

selftest-G1-1215-022917:
    02:46:59 + 1061s  selftest: BUILD FAILED: coretests (c7642b2e48b25586091d), so (c878cee240384fcee2af) -- see /home/dave/Dev/fsc/.cache/wave/waves/selftest-G1-1215-022917/selftest/build.log; every claim/item that pins a failed or different build FAILS
    02:46:59 + 1062s  claim:G1:2: FAIL (build failed: so)
    02:46:59 + 1062s  claim:G1:0: FAIL (build failed: so)
    02:46:59 + 1062s  claim:G1:1: FAIL (build failed: so)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
