#!/usr/bin/env bash
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG1; R=/home/dave/Dev/fsc/fakegpu/runs; cd $S
for round in 1 2 3 4 5 6 7 8 9 10; do
  for j in a b; do n=nhl$round$j; TREE=tree3 TIMEOUT=700 GUEST_TIMEOUT=560 ./m.sh $n --machine q35 "kms:mst,sink=mst:2560x1440+[1920x1080+1920x1080],mstport=2,swap=back${DBG-,debug=1}" > $S/$n.txt 2>&1 & done; wait
  for j in a b; do n=nhl$round$j; if grep -a -q HWLINT $R/trackG1-m-$n/linux/qemu-stderr.log; then echo "REPRO $n"; exit 0; fi; f=$R/trackG1-m-$n/linux/qemu-stderr.log; echo "$n clean: $(grep -a -c 'DIAG irq_hpd' $f) overlaps; $(grep -a 'DIAG hpd' $f | sed 's/.*DIAG //' | tr '\n' ' ')"; rm -rf $R/trackG1-m-$n; done
  echo "round $round clean"
done
