# Wave set A/1215-032733-2163513

- status: PENDING (queued); never gated
- submitted: 2026-12-15 03:27:33
- base baseline: 6b58ddfab54042f9
- --after: Q3
- files: 12 changed

## Description

A (after Q3): audio, two dissimilar codecs on the PCH HDA, Linux verdict + an OS driver.
(1) fakegpu/multi/audio: analog=alc256 option adds Q3's hda-realtek-alc (Realtek ALC256, System76 darp8 identity: controller class 0x040300, SSID 1558:7716) next to the iDisp HDMI codec. Linux verdict (analog.sh + analog_check.py): snd_hda_codec_alc269 picks ALC256_FIXUP_SYSTEM76_MIC_NO_PRESENCE; pcmpat pattern playback checked frame-exact by the codec model, routed to speaker / headphone by auto-mute; capture checked frame-exact in the guest from the internal mic and the headset mic; combo jack driven over QMP (relay of "@@audio-jack" console lines), CTIA/OMTP/headphone modes via coef 0x45/0x46; plug while the controller is runtime-suspended (link reset) wakes it via STATESTS+PME. dev_memory 2048 for ADL-P.
(2) os/hda.fs + os/hda_test.fs (+ os/files.txt lines after igc_test.fs, kernel.fs hdaBootAll () after igcBoot (), as a diff): HD Audio driver. One controller-owner proc probes/inits the controller and codecs itself and owns CORB/RIRB, MSI, stream descriptors, codec verbs and jack unsols; kernel only makes the rings. Clients talk only via rings + bufs: audCtl/audAck commands (start/drain/stop/status), audFill/audDone PCM bufs per stream (no PCM in GC heaps; DMA ring is driver pages), status record bufs, audEvents jack events. Both codecs enumerated (analog: speaker/HP/mic paths + auto-mute; display: digital pins/presence/ELD). Position from the DMA position buffer, LPIB delay tracked (FIFO), underruns (incl. late refills) play silence and keep the DMA running, capture overruns drop. Test client (64 KiB heap, GC churn): playback to speaker and headphone frame-exact at the codec, capture frame-exact, jack via QMP, forced underrun/overrun counted; reports both procs' GC pauses (all collections idle-time, no underrun).
Claims: ADL-S gpu+audio; igt inject-audio+audio; ADL-P gpu+audio:analog=alc256 (Linux); OS mode audio:analog=alc256.

## Claims (tests)

    bash harness/multi/multi.sh --mode linux gpu audio | tee /dev/stderr | grep -Eq "^linux +audio +PASS"
    o=$(bash harness/multi/multi.sh --mode linux "igt:kms_hdmi_inject@inject-audio,sink=hdmi:1920x1080" audio); echo "$o"; echo "$o" | grep -Eq "^linux +audio +PASS" && echo "$o" | grep -Eq "^linux +igt:kms_hdmi_inject@inject-audio.* PASS +igt: 1 PASS"
    bash harness/multi/multi.sh --mode linux gpu audio:analog=alc256 | tee /dev/stderr | grep -Eq "^linux +audio:analog=alc256 +PASS"
    bash harness/multi/multi.sh --mode os audio:analog=alc256 | tee /dev/stderr | grep -Eq "^os +audio:analog=alc256 +PASS"

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
