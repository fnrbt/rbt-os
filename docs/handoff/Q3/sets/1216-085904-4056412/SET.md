# Wave set Q3/1216-085904-4056412

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 08:59:04
- base baseline: 929207ef4a891bca
- --after: Q2
- files: 6 changed

## Description

Q3 (after Q2): track A's analog codec + HDA wake. (1) New hda-realtek-alc device (hw/audio/hda-realtek-alc.c): Realtek ALC256 analog codec as on System76 darp8 (second audio device per the two-devices rule), streams on the QEMU virtual clock (replay-safe), single vmstate section. (2) intel-hda.c (cAVS only): WAKEEN/STATESTS are resume-well (survive CRST#), STATESTS set for each codec on leaving link reset; an unsolicited response while the link is in reset becomes a wake (STATESTS + PME_Status if PME_En, logged once per event). A's verdict on its build: ADL-P + audio:analog=alc256 PASS 31 checks (darp8 quirk, bit-exact playback/capture, jack via QMP, PME wake from runtime suspend); ADL-S igt inject-audio still PASS. New gate_smokes.sh hda mode: intel-hda-adl at 1f.3 + hda-realtek-alc: STATESTS after CRST#, VENDOR_ID 0x10ec0256 via the immediate command interface, STATESTS/WAKEEN kept across link reset. (Resubmit: fsc_smoke.c's IRQ handler now counts only interrupts that advanced the device's IRQS counter, returning IRQ_NONE otherwise. This fixes the KVM shared-INTx overcount that failed gate_smokes default intx in wave 1216-044307 and keep:Q:0 on the baseline.)

## Claims (tests)

    bash fakegpu/qemu/test/gate_smokes.sh hda
    bash fakegpu/qemu/test/gate_smokes.sh

## Selftest of this exact set

PASS 2026-12-16 08:58:55 in selftest-Q3-1216-081950

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)
