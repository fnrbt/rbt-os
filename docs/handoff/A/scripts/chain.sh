#!/bin/bash
A=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackA
cd /home/dave/Dev/fsc
T1='bash harness/multi/multi.sh --mode os gpu:edp1024_hdmi1920x1080 audio:display=1 | tee /dev/stderr | grep -Eq "^os +audio:display=1 +PASS"'
T2='bash harness/multi/multi.sh --mode os audio:analog=alc256 | tee /dev/stderr | grep -Eq "^os +audio:analog=alc256 +PASS"'
run() { n=$1; ov=$2; after=$3
  args=(A$n $A/$ov --after $after --desc "$(cat $A/set_desc$n.txt)" --test "$T1" --test "$T2")
  tools/wave/w selftest "${args[@]}" > $A/runs/selftest-A$n-fd.log 2>&1; rc=$?
  echo "A$n selftest rc=$rc"; grep -E "^(PASS|FAIL)|REFUS|compose" $A/runs/selftest-A$n-fd.log | cut -c1-120
  [ $rc = 0 ] || { tail -4 $A/runs/selftest-A$n-fd.log | cut -c1-250; return 1; }
  tools/wave/w submit "${args[@]}" --replace 2>&1 | grep -E "submitted|REFUSED" | cut -c1-200
}
run 5 ovP A3,RC.22 && run 6 ovP6 A5,A2 && run 7 ovP7 A6
