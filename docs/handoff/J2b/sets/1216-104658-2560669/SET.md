# Wave set J2b/1216-104658-2560669

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:46:58
- base baseline: 7505832afda3fa82
- --after: J2
- files: 33 changed

## Description

J2b (after J2 set 2; selftest 5/5 PASS): Intel display platform refactor, no behaviour change. New os/intel_info.fs (DispInfo / PortInfo record types, PHY types combo/DKL/SNPS/C10/C20, feature+WA bits) and os/intel_platforms.fs (static ADL-S and ADL-P records built at module init like i915 const intel_display_device_info: per-slot port/PHY/PHY type/TC/SDE bit/pulse reg+shift/GMBUS pin/TRANS_CLK_SEL; pipe-well layout, combo PHY masks, DBUF slices/tracker, cdclk tables, PLL count, DPCLKA layout, buf-trans tables, PIPE_CHICKEN, feature bits; PCI id -> platform). mdAdlp removed from all 47 sites: generic code asks mdPt s / mdPhyType s / mdHas feat / (mdI ()).X. PHY dispatch = one match per op on the port PHY type (no closures: GC-root rule). Adding a platform = a record (+ a PHY module only for a new PHY). Goldens: s-dp1080/s-hdmi1080 pre-existing and still pixel-exact; 11 rows blessed FRESH (no prior history: s-dp1440 s-dp4k s-hdmi4k p-b-dp1080 p-b-hdmi1080 p-b-hdmi4k p-tc1 p-tc2-x2 p-tc3-hdmi p-tc4-4k p-tc3-tbt), each from a Linux strict PASS + HWLINT 0 run AND an independent content check (new fakegpu/harness/j2_content_check.py; see reference/j2/PROVENANCE.txt). New TBT hotplug ctl (TC1 unplug, TC3 Thunderbolt plug/unplug, TC2 DP-alt x2 plug).

## Claims (tests)

    NAME=s-dp1080 EXTRA_MODEL_ARGS="--ext-sink dp:1920x1080" bash fakegpu/harness/accept_modeset.sh
    NAME=s-hdmi1080 EXTRA_MODEL_ARGS="--ext-sink hdmi:1920x1080" bash fakegpu/harness/accept_modeset.sh
    NAME=p-tc3-tbt EXTRA_MODEL_ARGS="--platform adl-p --ext-sink dp:2560x1440 --ext-port tc3 --tc-mode tbt" bash fakegpu/harness/accept_modeset.sh
    NAME=p-tc2-x2 EXTRA_MODEL_ARGS="--platform adl-p --ext-sink dp:2560x1440 --ext-port tc2 --tc-mode dp-alt:2" bash fakegpu/harness/accept_modeset.sh
    NAME=hp-p-tbt EXTRA_MODEL_ARGS="--platform adl-p --ext-sink dp:2560x1440 --ext-port tc1 --tc-mode dp-alt" CTL_SCRIPT=fakegpu/harness/reference/j2/hp-tbt.ctl DONE_RE_CTL="plugged: pipe B lit \(#4\)|FAILED|KERNEL PANIC" TIMEOUT=200 bash fakegpu/harness/accept_modeset.sh

## Selftest of this exact set

PASS 2026-12-16 10:46:55 in selftest-J2b-1216-084913

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

NOT CAPTURED (PNG goldens excluded by the wind-down rule; regenerate with UPDATE_GOLDEN=1 and check by eye): fakegpu/harness/reference/j2/p-tc3-tbt_pipeA.png (23427 bytes); fakegpu/harness/reference/j2/s-hdmi4k_pipeA.png (23427 bytes); fakegpu/harness/reference/j2/p-b-dp1080_pipeB.png (28731 bytes); fakegpu/harness/reference/j2/p-tc2-x2_pipeB.png (34772 bytes); fakegpu/harness/reference/j2/p-tc4-4k_pipeA.png (23538 bytes); fakegpu/harness/reference/j2/s-dp1440_pipeA.png (23520 bytes); fakegpu/harness/reference/j2/p-b-dp1080_pipeA.png (23252 bytes); fakegpu/harness/reference/j2/s-hdmi4k_pipeB.png (49075 bytes); fakegpu/harness/reference/j2/p-b-hdmi1080_pipeA.png (23252 bytes); fakegpu/harness/reference/j2/s-dp1440_pipeB.png (34827 bytes); fakegpu/harness/reference/j2/p-tc3-tbt_pipeB.png (34769 bytes); fakegpu/harness/reference/j2/p-tc4-4k_pipeB.png (49160 bytes); fakegpu/harness/reference/j2/p-tc3-hdmi_pipeB.png (28731 bytes); fakegpu/harness/reference/j2/p-b-hdmi4k_pipeB.png (49075 bytes); fakegpu/harness/reference/j2/p-b-hdmi1080_pipeB.png (28731 bytes); fakegpu/harness/reference/j2/p-tc2-x2_pipeA.png (23440 bytes); fakegpu/harness/reference/j2/s-dp4k_pipeA.png (23520 bytes); fakegpu/harness/reference/j2/p-tc1_pipeA.png (23252 bytes); fakegpu/harness/reference/j2/p-b-hdmi4k_pipeA.png (23427 bytes); fakegpu/harness/reference/j2/p-tc3-hdmi_pipeA.png (23252 bytes); fakegpu/harness/reference/j2/p-tc1_pipeB.png (28731 bytes); fakegpu/harness/reference/j2/s-dp4k_pipeB.png (49149 bytes); 
