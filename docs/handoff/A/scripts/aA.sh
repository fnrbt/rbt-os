#!/bin/bash
A=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackA
cd /home/dave/Dev/fsc
args=(A $A/ovsub --after Q3 --desc "$(cat $A/set_descA.txt)"
 --test 'bash harness/multi/multi.sh --mode linux gpu audio | tee /dev/stderr | grep -Eq "^linux +audio +PASS"'
 --test 'o=$(bash harness/multi/multi.sh --mode linux "igt:kms_hdmi_inject@inject-audio,sink=hdmi:1920x1080" audio); echo "$o"; echo "$o" | grep -Eq "^linux +audio +PASS" && echo "$o" | grep -Eq "^linux +igt:kms_hdmi_inject@inject-audio.* PASS +igt: 1 PASS"'
 --test 'bash harness/multi/multi.sh --mode linux gpu audio:analog=alc256 | tee /dev/stderr | grep -Eq "^linux +audio:analog=alc256 +PASS"'
 --test 'bash harness/multi/multi.sh --mode os audio:analog=alc256 | tee /dev/stderr | grep -Eq "^os +audio:analog=alc256 +PASS"')
tools/wave/w selftest "${args[@]}" > $A/runs/selftest-Ar.log 2>&1; rc=$?
grep -E "^(PASS|FAIL)|REFUS|compose" $A/runs/selftest-Ar.log | cut -c1-140
if [ $rc = 0 ]; then tools/wave/w submit "${args[@]}" --replace 2>&1 | grep -E "submitted|REFUSED|unknown|error" | cut -c1-250; else echo "selftest rc=$rc"; tail -4 $A/runs/selftest-Ar.log | cut -c1-250; fi
