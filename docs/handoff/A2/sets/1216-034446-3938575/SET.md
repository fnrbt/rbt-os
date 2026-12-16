# Wave set A2/1216-034446-3938575

- status: PENDING (queued); never gated
- submitted: 2026-12-16 03:44:46
- base baseline: f8e899d5335f1f34
- --after: A Q4 J2d
- files: 12 changed

## Description

A2 (after A, Q4, J2d): HDMI/DP display audio in the fsc OS, plus a frame-exact display-audio verdict on Linux and in the OS.
(1) New os/intel_audio.fs, placed after intel_dp.fs in files.txt. It runs in the GPU proc and is the display half of i915 intel_audio.c (Linux 7.0):
  - Codec enable (hsw_audio_codec_enable): AUDIO_OUTPUT_ENABLE, vblank, ELD_VALID cleared, then hsw_audio_config_update. For HDMI that is the pixel-clock index plus N from the 24bpp table, with AUD_M_CTS on hardware M. For DP it is N_VALUE_INDEX.
  - Codec disable runs before the transcoder goes off.
  - The ELD is built with drm_edid_to_eld rules. As in i915, the hardware ELD stays invalid.
  - Audio is enabled only on DP/HDMI sinks whose EDID has CTA audio (drm_detect_monitor_audio).
  - get_power: the PW_3 well on display 12, PW_2 on display 13. The first get writes AUD_FREQ_CNTRL = AUD_FREQ_GEN12 and sets AUD_PIN_BUF_ENABLE.
  - AUD_TS_CDCLK M/N on display 13.
(2) i915's audio component is replaced by two rings, created by the kernel in hdaBoot (ARCHITECTURE RULE: no shared state, no cross-proc calls):
  - audDispReq: adGetPower, adPutPower, adSyncRate, adGetEld.
  - audDispEv: adEvNotify (pin_eld_notify), adEvEld (ELD bytes in the message), adEvPower (CDCLK).
  The GPU proc serves requests from its 20 ms hotplug service tick.
(3) Four one-line hooks in J2's files, agreed with J2; J2d does not touch these call sites:
  - mdEnable: mdAudioOn
  - mdDisable: mdAudioOff, first
  - mdAdoptPipe: mdAudioOn, so adopted firmware-lit outputs get audio
  - mdHpdService: mdAudioService
(4) os/hda.fs: the display codec playback path, following Linux intelhdmi:
  - vendor verb 0x781 bit 0 (enable all pins);
  - TGL+ port-to-pin map;
  - pin conn_sel set to the converter;
  - 2 channels, channel map, HDMI or DP audio infoframe in DIP packet 0 (best effort);
  - pin OUT, sync_audio_rate.
  New command audCmdSink selects the analog or display sink. New status fields AS_DISP_PORT, AS_DISP_ELD, AS_DISP_SADS and AS_SINK.
  os/hda_test.fs: when a display sink with audio is present, plays 94 periods of the pattern to it. The analog suite is unchanged.
(5) hda-intel-hdmi.c (agreed with Q): adds a per-converter pcmpat check and a stream-stop log line. The line reports pattern ok/bad/tail, frames delivered over a live route, pin, port, channel count, and whether the infoframe was sent. A route is live when a pin has OUT enabled, its conn_sel points at the converter, and the port has AUDIO_OUTPUT_ENABLE. The codec's behaviour is unchanged. 0001 was regenerated with mkpatch.sh on Q3 + Q4 + this change; only the hda-intel-hdmi.c hunk differs.
(6) multi audio hook:
  - New option display=1 (OS mode).
  - os_check.py gains display rules and a mode argument.
  - New hdmi_check.py.
  - The Linux guest plays pcmpat to the HDMI PCM when a monitor is present. The host then requires all of: every frame correct, every frame to the sink, 2 channels, infoframe sent.
Measured locally:
  - Linux, gpu:edp1024_hdmi1920x1080 audio: 144000/144000 frames to pin 0x0c port 5, infoframe sent, i915 strict PASS.
  - OS, same seed with display=1: GPU proc enabled audio on port F (TC3), transcoder B, ELD 36 bytes. HDA proc got the ELD by message ('FSC HDMI 1920', 1 SAD). 96256/96256 frames to pin 0x0c, infoframe sent, 0 underruns.
  - OS analog regression (audio:analog=alc256): PASS, 20 checks.
  - OS, ADL-P laptop seed with Type-C DP + analog: analog PASS. The DP sink's EDID has no CTA block, so audio is correctly left off, as i915 does.
Gap: OS DP audio playback is untested, because no reference seed has a DP sink with audio (only the 4K DP EDID carries it).
REMOVES A:hda_test.fs 'no analog endpoints' early exit (same owner), replaced by display-or-analog dispatch: a machine with only a display sink is now tested too.
 Drain fix: playback drain completes when the link position has passed the last byte (DMA total - (posbuf - LPIB) FIFO), not when posbuf has; under L's scheduler timing the old check cut the last 15-46 frames (codec saw 96210-96241/96256).

## Claims (tests)

    bash harness/multi/multi.sh --mode linux gpu:edp1024_hdmi1920x1080 audio | tee /dev/stderr | grep -Eq "^linux +audio +PASS"
    bash harness/multi/multi.sh --mode os gpu:edp1024_hdmi1920x1080 audio:display=1 | tee /dev/stderr | grep -Eq "^os +audio:display=1 +PASS"
    bash harness/multi/multi.sh --mode os audio:analog=alc256 | tee /dev/stderr | grep -Eq "^os +audio:analog=alc256 +PASS"

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
