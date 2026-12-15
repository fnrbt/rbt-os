# Track A: audio (Intel display audio + analog HDA, OS HDA driver)

## What A owns
- **QEMU HDA side.** These files are in `fakegpu/qemu/device/tree/hw/audio/`. Q owns the QEMU tree and submits changes there for A.
  - `intel-hda.c`: the ADL PCH controller `intel-hda-adl`. It includes:
    - the resume-well WAKEEN/STATESTS registers;
    - the codec wake while the link is in reset, which raises STATESTS and PME_Status;
    - the cAVS bits.
  - `hda-intel-hdmi.c`: the iDisp codec, ADL-S 0x80862815 or ADL-P 0x8086281c. Its pin state comes from `fakegpu_audio_pin`.
  - `hda-realtek-alc.c`: the Realtek ALC256 codec, as in the System76 darp8 laptop. It has:
    - the combo jack;
    - coefficients 0x45/0x46 for headset type detection;
    - a pcmpat playback check and capture generator.
  - The `fakegpu_audio_pin` link. The ABI is in `include/hw/display/fsc_audio.h`. The model side is `fakegpu/Core/Audio.fs`, which belongs to G1.
- **Multi hook `fakegpu/multi/audio/`.** It contains:
  - host.sh, guest.sh, analog.sh, analog_check.py, os_check.py;
  - the tools pcmpat.c, hdaverb.c, hda_pins.c, hdmi_light.c;
  - audio_qmp.py, codec_cmp.py, ref_codec_*.txt.
- **OS driver.**
  - `os/hda.fs` is the controller-owner proc. Clients use rings and bufs only.
  - `os/hda_test.fs` is the client test proc.
  - Hooks: the `os/files.txt` lines (after igc_test.fs) and `hdaBootAll ()` after `igcBoot ()` in `os/kernel.fs`.

## Landed
- A/1214-223345-3112689: the display-audio multi hook and the Linux verdict.
- The kmods `install`-rule fix in harness/multi/multi.sh landed earlier.

## Pending (R exports these as branches)
- **Q3/1215-032001-2021150 (Q's set).** It carries A's QEMU patch: `trackA-alc256-wake.patch` (hda-realtek-alc.c, intel-hda.c wake model, meson line) with gate_smokes mode `hda`.
- **A/1215-032733-2163513, submitted `--after Q3`.** It contains:
  - the analog hook files;
  - os/hda.fs and os/hda_test.fs;
  - the files.txt/kernel.fs hooks (patch `os-hda-hooks.patch`).

  Its claims:
  1. `multi.sh --mode linux gpu audio` → `linux audio PASS`
  2. `multi.sh --mode linux "igt:kms_hdmi_inject@inject-audio,sink=hdmi:1920x1080" audio` → audio PASS and igt 1 PASS
  3. `multi.sh --mode linux gpu audio:analog=alc256` → PASS
  4. `multi.sh --mode os audio:analog=alc256` → PASS

  Local results:
  - r36: Linux analog, 31 checks.
  - r35: igt.
  - r42: OS, 20 checks.

  In r42, speaker and headphone playback were each 96256/96256 frames correct at the codec, and internal-mic capture was frame-exact. A 600 ms stall gave 22 underruns, and a capture stall gave overruns. The client did 20 GC collections, all at idle, max 1.8 ms. The ring is 8 × 4096 B (171 ms).

## Unsubmitted work
- `handoff/A/overlay/fakegpu/qemu/device/tree/hw/audio/hda-intel-hdmi.c`: a pattern check and route/infoframe log for HDMI/DP playback. It is **not compiled or tested**. See overlay/NOTES.txt and docs/hdmi-codec-pattern-check.diff.
- Scripts used for building and submitting are in `handoff/A/scripts/`: resub.sh, mkosfarm.sh (B_ROOT farm), mkospatch.sh, run.sh, set_desc.txt. They contain scratch paths, so adapt them.
- QEMU patches are in `handoff/A/patches/`: trackA-display-audio.patch (landed through Q earlier), trackA-alc256-wake.patch (in Q3), and os-hda-hooks.patch (in the A set).
- ALC256 and darp8 references are in `handoff/A/refs/`: coreboot verb tables and devicetree, firmware-open collector dumps, and a Dell ALC256 codec dump. Two sources were left out because they contain personal data:
  - an alsa-info dump from a NUC11 TGL system, which contains a MAC address;
  - the GitHub issue texts omarchy#11660 and nullmoth/1401#234, which gave the coef 0x10 and 0x46/0x36 notes. Refetch them if needed.

## Open bugs and gaps
- **ALC256 coefficient reads with unknown reset values:** 0x20/0x00, 0x53/0x02, 0x57/0x04, 0x57/0x05. They return modelled values without a cited source.
- **Coefficient 0x46 sense semantics are assumed.** The model reports the jack type only while 0x45 bit 10 is set (the x089 test bias). This is what fixed OMTP being misdetected as CTIA after runtime resume (r32/r34). It has not been confirmed against hardware documentation.
- **OS HDMI/DP audio is not done.** The OS driver enumerates the iDisp codec (9 pins) but never plays to it.
- **Driver wake lag of up to 2 periods** under cooperative scheduling (behind-max 2). Because of this the ring is 171 ms. The coordinator's target is 40 ms or less, after L's wake fix.
- **The OS MSI ISR uses `igcWriteStub`** (flag, wake, EOI). L's `isrEmitWakeStub` is not in the tree yet.
- **The OS test never collected garbage outside idle time.** It does not prove the GC can't cause underruns when collections happen under load.

## Next steps, in order
1. Confirm that Q3 and then A/1215-032733 land. If A is deferred because Q3 failed, resubmit after Q's fix.
2. **HDMI/DP audio in the OS** (coordinator task 1):
   1. **Codec:** compile and test the hda-intel-hdmi.c change above. Submit it through Q.
   2. **Display side:** add a new `os/intel_audio.fs` placed before `intel_modeset.fs`. It runs in the GPU proc and follows i915 `intel_audio.c` (Linux 7.0):
      - **Codec enable** at the end of a successful `mdEnable` for HDMI/DP outputs whose EDID has CTA basic audio:
        1. `AUD_PIN_ELD_CP_VLD |= AUDIO_OUTPUT_ENABLE(trans)`
        2. wait for vblank
        3. clear `ELD_VALID(trans)`
        4. `hsw_audio_config_update`: for DP, AUD_CONFIG N_VALUE_INDEX; for HDMI, the pixel clock index and N, then AUD_M_CTS_ENABLE.
      - **Codec disable** at the start of `mdDisable`.
      - **Adopted lit outputs** (mdAdoptPipe) get audio enabled after adoption.
      - **Hooks:** one call each in J2's mdEnable and mdDisable, and one in the adoption path. Tell J2 (af41bfe28d0b91a98) and chain after J2's sets. J2/J2b/J2c/J2d are reshaping these files; see the J2c selftest tree.
   3. **Messages instead of the i915 audio component.** Use rings between the HDA proc and the GPU proc, created by the kernel in hdaBoot, with no shared state. The GPU proc polls its ring from its 20 ms service tick.
      - **HDA → GPU requests:**
        - GET_POWER: the first one writes AUD_FREQ_CNTRL=AUD_FREQ_GEN12 and sets AUD_PIN_BUF_CTL AUD_PIN_BUF_ENABLE.
        - PUT_POWER
        - CODEC_WAKE_OVERRIDE: toggles HSW_AUD_CHICKENBIT SKL_AUD_CODEC_WAKE_SIGNAL.
        - GET_CDCLK
        - SYNC_AUDIO_RATE(port, trans, rate)
        - GET_ELD(port, trans): the ELD comes back in a buf. Build it from the EDID with drm_edid_to_eld rules (ELD v2 header, monitor name, SADs, speaker allocation, connection type).
      - **GPU → HDA event:** PIN_ELD_NOTIFY(port, trans), sent on audio enable and disable.
      - At init, write AUD_TS_CDCLK_N/M (display version 13 and later, i.e. ADL-P).
   4. **HDA side** (snd-hda intelhdmi sequence):
      1. Set vendor verb 0x781 bit 0 (enable all pins).
      2. On notify, map port to pin with the TGL+ port map (pin index = DDI port).
      3. Pick a free converter, then SET_CONNECT_SEL.
      4. Set the converter's stream and format, and the channel count (0x72D).
      5. Set the channel map (0x734).
      6. Write the audio infoframe (0x730/0x731/0x732 best effort).
      7. Set DIGEN (0x70D).
      8. Set pin OUT (0x707 0x40).
      9. Send SYNC_AUDIO_RATE.
      10. Play the pattern.
      Extend the client API with a sink select (analog or hdmi:port).
   5. **Test:** `multi.sh --mode os gpu:edp1024_hdmi1920x1080 audio` (ADL-S; firmware has HDMI lit on pipe B in the baseline). For DP on ADL-P together with the analog codec, use `gpu:laptop_edp1920x1080_tc1dp2560x1440 audio:analog=alc256`.
      - os_check.py currently requires analog=alc256. Add a display-only mode and check the new `hda-intel-hdmi: playback` line: ok == frames, sink == frames, infoframe 1.
3. **USB Audio Class 2 headset** (coordinator task 2): add it on the fakeusb infrastructure (fakeusb/Core, `fsc-usb-model` QEMU device; the C270 already has a UAC1 microphone). snd-usb-audio is the Linux judge. Then write an OS driver behind the same client ring API as hda.fs. Coordinate with W (a0dd80f6b1184d19c, owner of fakeusb).
4. After L's wake fix lands (coordinator task 3):
   1. Replace igcWriteStub in hda.fs with `isrEmitWakeStub`.
   2. Measure behind-max and wake lag again.
   3. Shrink the ring, audPeriodBytes × audPeriods, toward 40 ms or less.
   4. Keep the xrun test: a 600 ms stall should still underrun cleanly.

## External inputs
- **Host Linux 7.0 kernel and its modules** (snd_hda_intel, snd_hda_codec_intelhdmi, snd_hda_codec_alc269) are used by the multi Linux mode. No custom firmware is needed for audio.
- **aplay, arecord and amixer** (alsa-utils) are copied from the host into the initrd.
- **Linux sources consulted:**
  - sound/hda (realtek/alc269, codecs/hdmi/intelhdmi.c, controllers/intel.c);
  - drivers/gpu/drm/i915/display/intel_audio.c.
  A copy of the latter is in the G1 scratch ksrc. The A ksrc was trimmed to sound/hda.
- **IGT kms_hdmi_inject** (inject-audio) comes from the igt hook (G1).
- **mdai** was not used by A.
