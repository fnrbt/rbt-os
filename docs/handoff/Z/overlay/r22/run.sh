#!/bin/bash
# selftest + submit Z.3, Z.5, Z.7 rebased on RC.22, in order
D=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackZ/r22
cd /home/dave/Dev/fsc
go() {
  s=$1; after=$2
  A=($s - --patch $D/$s.new.diff --replace --after $after --desc "$(cat $D/$s.desc)" --test "$(cat $D/$s.tests)")
  echo "=== $s selftest $(date +%T)"
  timeout 7200 tools/wave/w selftest "${A[@]}" > $D/st_$s.log 2>&1 || { echo "FAIL selftest $s"; tail -5 $D/st_$s.log; return 1; }
  tools/wave/w submit "${A[@]}" > $D/sub_$s.log 2>&1 || { echo "FAIL submit $s"; tail -5 $D/sub_$s.log; return 1; }
  tail -1 $D/sub_$s.log | cut -c1-120
}
go Z.3 Z.2,RC.2,RC.22 && go Z.5 P,RC.3,Z.4,RC.22 && go Z.7 JB,Z.6,RC.22
