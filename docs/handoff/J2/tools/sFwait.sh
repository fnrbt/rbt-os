#!/usr/bin/env bash
# Flag day: wait for J's new Ji (id != 1216-060748-3104391) -> selftest J2f.5 sF --after RC,J2f.4,RC.22,RB7.9,Ji -> submit --replace on 4/4.
# Then the intelBar0 drop (s9wait2.sh) is started.
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackJ2; cd /home/dave/Dev/fsc
until tools/wave/w status 2>&1 | grep -a '^  Ji ' | grep -vq '1216-060748-3104391'; do sleep 120; done
echo "Ji requeued $(date +%H:%M): $(tools/wave/w status 2>&1 | grep -a '^  Ji ' | cut -c1-40)"
AF=RC,J2f.4,RC.22,RB7.9,Ji
A=(); while IFS= read -r l; do [ -n "$l" ] && A+=(--test "$l"); done < $S/s7_claims.txt
tools/wave/w selftest J2f.5 $S/sF --after $AF --desc "$(cat $S/sF_desc.txt)" "${A[@]}" > $S/sF_selftest.log 2>&1; echo "rc=$?" >> $S/sF_selftest.log
np=$(grep -ac '^PASS' $S/sF_selftest.log)
if ! grep -q '^rc=0' $S/sF_selftest.log || [ "$np" -ne 4 ]; then echo "sF selftest NOT green (pass=$np)"; exit 1; fi
tools/wave/w submit J2f.5 $S/sF --replace --after $AF --desc "$(cat $S/sF_desc.txt)" "${A[@]}" 2>&1 | grep -a "submitted\|REFUSED\|error" | cut -c1-200
