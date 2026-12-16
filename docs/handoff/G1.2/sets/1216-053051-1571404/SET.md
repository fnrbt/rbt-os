# Wave set G1.2/1216-053051-1571404

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:30:51
- base baseline: f4218739c7ed43f6
- --after: G1
- files: 5 changed

## Description

G1.2 (after G1): eDP DSC panel + DP monitors with speakers. No MST changes.
- eDP DSC (--edp-knobs dsc=1): eDP DPCD rev 0x700 = 0x03 (eDP 1.4; i915 reads eDP DSC caps only from 1.4 on, else 0x01 as before), DSC caps 0x060.. with max compressed bpp 0x067/0x068 (12 bpp), no FEC (0x090 = 0: eDP has none). Dsc.fs judge shared by the DP sink and the eDP panel; the eDP panel is judged on the transcoder whose TRANS_DDI_FUNC_CTL selects DDI A (TGL+ has no TRANSCODER_EDP). Logs 'i915 edp panel: picture dsc=True'; HWLINT dp_dsc_config on a mismatch held 3 frames.
- DP audio sinks: --ext-sink dp:MODE-audio (and per MST dock port, mst:MODE-audio+...) = base EDID + CTA-861 extension with basic audio, LPCM 2ch 32/44.1/48 kHz ADB + speaker allocation FL/FR, no HDMI VSDB; i915 builds the ELD (1 SAD) and enables the audio codec on the DP pipe. New seed fakegpu/harness/reference/seed_laptop_edp1920x1080_tc1dp2560x1440audio.json = the ADL-P laptop seed with ext_sink dp:2560x1440-audio (GOP never enables audio, so the register state is the same), for track A's OS HDA claim.
Core tests: testDscEdp, testDpAudioEdid (833/833 on baseline + G1 + this).
kms_dsc claim uses the explicit non-joiner list: on display 12 dsc-basic-bigjoiner skips (no force_joiner debugfs before display 13) and the next joiner subtest asserts outside a dynamic block when i915_dsc_fec_support returns ENODEV for a crtc-less connector -> IGT SIGABRT; IGT/i915 behaviour, not the model's.
REMOVES G1:Aux.fs fixed eDP DPCD rev 0x01 line (now 0x03 with the dsc knob, else 0x01). REMOVES base:Dsc.fs inline DP judge body in onVblank (moved into the shared judge function, same checks).

## Claims (tests)

    WORKDIR=fakegpu/runs/wave-G1a-dscedp-$$ TIMEOUT=1400 GUEST_TIMEOUT=1300 FGPU_EXTRA='--edp-knobs dsc=1' harness/multi/multi.sh --mode linux --machine q35 'igt:kms_dsc@dsc-basic+kms_dsc@dsc-with-formats+kms_dsc@dsc-with-bpc+kms_dsc@dsc-with-bpc-formats+kms_dsc@dsc-with-output-formats+kms_dsc@dsc-with-output-formats-with-bpc,edp=2560x1600,timeout=900,budget=1250,mem=4096'
    WORKDIR=$PWD/fakegpu/runs/wave-G1a-audseed-$$ BACKEND_MODE=inqemu SEED_STATE=fakegpu/harness/reference/seed_laptop_edp1920x1080_tc1dp2560x1440audio.json EXTRA_MODEL_ARGS='--platform adl-p --edid-mode 1920x1080 --ext-sink dp:2560x1440-audio --ext-port tc1 --tc-mode dp-alt' TIMEOUT=200 bash fakegpu/harness/accept_linux.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
