#!/bin/bash
# Resubmit track A's set: fakegpu/multi/audio + os/hda*.fs (overlay) + os/files.txt/kernel.fs hooks (diff).
set -e
A=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackA; R=/home/dave/Dev/fsc
$A/mkospatch.sh >/dev/null
rm -rf $A/ovsub; mkdir -p $A/ovsub/os $A/ovsub/fakegpu/multi
cp -r $A/overlay/fakegpu/multi/audio $A/ovsub/fakegpu/multi/
cp $A/overlay/os/hda.fs $A/overlay/os/hda_test.fs $A/ovsub/os/
cd $R && tools/wave/w ${WCMD:-submit} A $A/ovsub --patch $A/handoff/os-hda-hooks.patch ${AFTER:---after Q3} --desc "$(cat $A/set_desc.txt)" \
  --test 'bash harness/multi/multi.sh --mode linux gpu audio | tee /dev/stderr | grep -Eq "^linux +audio +PASS"' \
  --test 'o=$(bash harness/multi/multi.sh --mode linux "igt:kms_hdmi_inject@inject-audio,sink=hdmi:1920x1080" audio); echo "$o"; echo "$o" | grep -Eq "^linux +audio +PASS" && echo "$o" | grep -Eq "^linux +igt:kms_hdmi_inject@inject-audio.* PASS +igt: 1 PASS"' \
  --test 'bash harness/multi/multi.sh --mode linux gpu audio:analog=alc256 | tee /dev/stderr | grep -Eq "^linux +audio:analog=alc256 +PASS"' \
  --test 'bash harness/multi/multi.sh --mode os audio:analog=alc256 | tee /dev/stderr | grep -Eq "^os +audio:analog=alc256 +PASS"'
