# Track A: audio (Intel display audio, analog HDA, USB Audio Class 2 headset, OS HDA driver)

Wind-down 2026-12-16. None of A's sets landed on 12-15 or 12-16. Everything is pending (R exports it) or in handoff/A/overlay (see overlay/NOTES.txt).

## What A owns
- **QEMU HDA side** (fakegpu/qemu/device/tree/hw/audio/; Q owns the tree and submits for A):
  - intel-hda.c (ADL PCH `intel-hda-adl`, resume-well WAKEEN/STATESTS, codec wake in link reset)
  - hda-intel-hdmi.c (iDisp codec 0x80862815 / 0x8086281c; pin state from the GPU model's `fakegpu_audio_pin`; A2 adds the playback pattern check and route/infoframe log)
  - hda-realtek-alc.c (ALC256 as on the System76 darp8 laptop: combo jack, coefficients 0x45/0x46, pcmpat)
- **Multi hook fakegpu/multi/audio/**: host.sh, guest.sh, analog.sh, analog_check.py, os_check.py, hdmi_check.py, audio_qmp.py, the pcmpat/hdaverb/hda_pins/hdmi_light tools, and the codec references.
- **OS:**
  - os/hda.fs: controller-owner proc; clients use rings and bufs only (M3 capabilities in A3)
  - os/hda_test.fs: client self-test
  - os/intel_audio.fs: display side in the GPU proc; i915 intel_audio.c sequence and ELD over messages
  - A2 adds hooks in intel_hpd.fs and intel_modeset.fs
- **fakeusb UAC2 headset (A4):**
  - Device 17ef:30d1: Core/Uac2.fs, harness/uac2_verdict.py, multi/headset/{host,guest}.sh
  - Linux judge: snd-usb-audio + hid-generic
- **OS UAC2 driver os/uac.fs:** unsubmitted, never compiled (overlay/uac).

## Landed today
None. (Earlier: A/1214-223345-3112689, the display-audio hook and Linux verdict.)

## Pending sets (left as they are; R exports them)
| set | --after | content | claims |
|---|---|---|---|
| A/1215-032733-2163513 | Q3 | analog hook, ALC256 option, first os/hda.fs, os/hda_test.fs, files.txt/kernel.fs hooks | linux gpu audio; igt kms_hdmi_inject@inject-audio + audio; linux audio:analog=alc256; os audio:analog=alc256 |
| A2/1216-034446-3938575 | A, Q4, J2d | HDMI/DP display audio in the OS (intel_audio.fs, hda.fs display sink), hda-intel-hdmi.c pattern check, hdmi_check.py, drain fix | linux gpu:edp1024_hdmi1920x1080 audio; os gpu:edp1024_hdmi1920x1080 audio:display=1; os audio:analog=alc256 |
| A3/1216-055006-2354807 | A2, M3, L | HDA bufs as M3 capabilities (ringSetReader, bufTake, bufCapStrict) | os audio:display=1 (edp1024_hdmi1920x1080); os audio:analog=alc256 |
| A4/1216-042206-238262 | W | UAC2 headset on fakeusb + Linux verdict (period-aligned aplay, first-frame 0, HID vol-up) | fakeusb/harness/wave_test.sh; linux headset |
| A5/1216-054039-1845292 | A3, RC | int32 port step 1 (KPtr/MmioBase/DmaAddr) | the two OS audio claims |
| A6/1216-055947-2813371 | A5, A2, RC.2 | port step 2 (kZero/kCopy/kRaw, dmaLo32/dmaHi32, msg payload helper; intel_audio.fs) | the two OS audio claims |
| A7/1216-065529-556442 | A6, RC.5 | port step 3 (syncUs timeouts, mmioMapRange BAR) | the two OS audio claims |

### Required actions on the pending sets
- **A** (R's prune): its fresh selftest after Q3 FAILED on the two analog claims because the QMP socket path was too long (below). Resubmit with overlay/A-sockfix (`--replace`, `--after Q3`, same 4 claims) once Q3 is pending again.
- **A5/A6/A7** are on RC.22 flag-day hold. Use the retyped files in overlay/A5-rc22, A6-rc22, A7-rc22, then selftest and `--replace` in order: A5 `--after A3,RC.22`; A6 `--after A5,A2`; A7 `--after A6`. Scripts: handoff/A/scripts/chain.sh (sequence) and fix.py (the REVIEW hand-fixes).
- **Every A set with an analog claim** (A, A2, A3, A5, A6, A7) fails while the audio hook builds its QMP socket under a deep run dir. Fix it once: either A-sockfix, or (preferred, coordinator ask) `"${DEV_SOCK_DIR:-$DEV_DIR}/audio-qmp.sock"` after R5/1216-101850-1629375 lands.

## Unsubmitted work
See handoff/A/overlay/NOTES.txt:
- A-sockfix and A2-sockfix (hook socket fix)
- A5/A6/A7 RC.22 retypes
- uac/ (OS UAC2 driver, ISO_OUT xhci patch, build/run scripts)

## Open bugs and evidence
- **QMP socket path over 108 bytes** in wave selftest trees (selftest-A-1216-084600 claim_A_2/3 qemu-stderr: "UNIX socket path ... is too long"). This is systemic: _fgpu.sh ctl=qmp and the ACPI hook had it too. R fixed it centrally (b 7408775 B_SOCK_DIR; R5 adds DEV_SOCK_DIR). A's hook still needs the switch.
- **Analog flake:** one run of A5's analog claim had 1 playback underrun (delay-max 96 vs the usual 47). GC pause times matched passing runs, so it looked like host load, and the rerun passed. If it recurs, look at driver wake lag (cooperative scheduling).
- **Driver wake lag up to 2 periods** (behind-max 1-2). The ring is 8 x 4096 B (171 ms). The coordinator's target is 40 ms or less, after L's ISR wake helper (isrEmitWakeStub) lands. hda.fs still uses igcWriteStub for MSI.
- **Display-chain stall:** the LX chain (idle HLT / timer lost wakeups) stalled the A3 display claim. L folded LF's timer re-arm into L/1216-052705, which fixes it. LX is withdrawn. Evidence: trackA/keep/mondump.txt (not copied: scratch).
- **ALC256 coefficient reset values** 0x20/0x00, 0x53/0x02, 0x57/0x04, 0x57/0x05 are modelled without a cited source. The 0x46 sense semantics (type reported only while 0x45 bit 10 is set) are assumed; they fixed the OMTP/CTIA misdetection after runtime resume.
- **snd-usb-audio 7.0 lowlatency drain never sends the last partial period.** usbmon showed 87979 of 88200 frames submitted. This is Linux behaviour, so the headset guest plays period-aligned streams (period = rate/10, buffer = rate*2/5).

## Next steps, in order
1. Fix the audio hook socket path: `${DEV_SOCK_DIR:-$DEV_DIR}` once R5 lands, or A-sockfix now. Resubmit A `--replace --after Q3` (fresh selftest; R prunes stale sets).
2. Resubmit A5/A6/A7 from the RC.22 retypes (chain above). Check that the int<bytes> arithmetic compiles and runs under fsc.
3. After RC's v1 layer (units/raw/addr/hw/dma/time/rt/stubs) lands, write ONE follow-up that moves hda.fs, hda_test.fs, intel_audio.fs (and uac.fs) onto it:
   - HDA controller and stream-descriptor registers as hw.fs register blocks with int<regoff> offsets
   - CORB/RIRB, BDL and position buffer via dma.fs
   - timeouts via time.fs
   - units on every dimensioned number
   - replace hdaMask32, tgL/tsL/tgK/tsK, hdaMsgK/adMsgK (msg helpers wait for M6's MsgH)
   Done means: hw lint 0, no --int32-report rows, no runtime knowledge outside rt.fs/stubs.fs.
4. OS DP audio claim on G1's seed. G1.2/1216-053051-1571404 adds `gpu:laptop_edp1920x1080_tc1dp2560x1440audio` (ADL-P, DP 2560x1440 with audio, 1-SAD ELD). Add `multi.sh --mode os gpu:laptop_edp1920x1080_tc1dp2560x1440audio audio:display=1` (plus analog=alc256 if wanted) as a claim `--after G1.2`.
5. OS UAC2 driver (overlay/uac):
   1. after W.2 lands, apply uac_xhci_patch.py, retype, and build
   2. test with run_os_uac.sh, then add the OS claim to the headset hook
   3. give W the ISO_OUT (op 16) xhci addition once it compiles
6. After L's isrEmitWakeStub lands: replace igcWriteStub in hda.fs, measure wake lag again, and shrink the ring toward 40 ms or less. Keep the xrun test (a 600 ms stall must underrun cleanly).

## Rulings to keep
- **FIDELITY:** model what real hardware does as judged by the Linux drivers (strict i915/snd-hda/snd-usb-audio dmesg, IGT). Never shape a model to suit our OS.
- **ARCHITECTURE:** procs talk only by messages on rings plus refcounted buf handles. No cross-proc closures. ISRs only set a WaitFlag or wake. HDA <-> GPU display audio goes over rings (audDispReq/audDispEv), never shared state.
- **Heap:** no proc-heap pointers in module mutables. Bulk data lives in out-of-heap bufs. Module-level F# arrays used as SHARED tables must become raw pages with typed views (OS_TRACKS 9.3). The HDA tables are already raw (hdaMem).
- **Port** (OS_TRACKS.txt, LAYER_NOTICE.txt):
  - int = 32-bit; addresses are KPtr/PAddr/MmioBase/DmaAddr; handles BufH (rings and msgs stay int until M6)
  - KPtr offsets are int<bytes> (RC.22), with the unit given at the source
  - no +/- directly on unit-typed addresses (kAdd/kDiff)
  - no new local helpers until the v1 layer; ask RC (a03f98aecb829e11b) for missing APIs
  - an int->int64 widening alone is rejected in review
- **Wave:** no direct edits to the shared tree. Overlays plus `w selftest` then `w submit`. Small sets chained with `--after`; fix red sets first. No bare dotnet/fsc builds (use `b slot --pe` and friends). Never /tmp. Headless only (never DISPLAY=:1). No git.
- **Two devices per class:** HDA analog (ALC256) plus display audio (iDisp), and the USB UAC2 headset, all behind the same client ring API.

## External inputs
- Host Linux 7.0 kernel and modules: snd_hda_intel, snd_hda_codec_intelhdmi, snd_hda_codec_alc269, snd-usb-audio, hid-generic. No audio firmware.
- alsa-utils (aplay, arecord, amixer) and evtest-style input reads come from the host into the initrd.
- Linux sources consulted: sound/hda (realtek/alc269, codecs/hdmi/intelhdmi.c, controllers/intel.c), sound/usb (endpoint.c, pcm.c), drivers/gpu/drm/i915/display/intel_audio.c.
- IGT kms_hdmi_inject@inject-audio comes from the igt hook (G1).
- ALC256/darp8 references are in handoff/A/refs/ (coreboot verb tables and devicetree, collector dumps). Two sources were left out because they contain personal data: a NUC11 alsa-info dump (MAC address) and two GitHub issue texts. Refetch them if needed.
- mdai was not used by A today.

## Files in handoff/A/
- overlay/: unsubmitted work + NOTES.txt
- scripts/: chain.sh, fix.py, aA.sh, older resub/mkos* scripts, setdescs/ (all set descriptions)
- patches/, refs/, docs/ from 12-15
