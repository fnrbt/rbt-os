#!/usr/bin/env bash
# coordinator 10:48: M chain in prio lane (M3, M6a, M8, M7a as each starts); release M2 CULPRIT hold on M2 resubmit
cd /home/dave/Dev/fsc
log() { echo "$(date +%T) $*" >> /home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackR/m-prio.log; }
done_m2=""; seen=" "
while :; do
  for t in M3 M6a M8 M7a; do
    for p in $(pgrep -f "^[^ ]*(python3|bash) .*wave/w selftest $t "); do
      case "$seen" in *" $p "*) continue;; esac
      tools/build/b prio $p "$t selftest; M chain ahead of OS work (coordinator)" vm=1 >/dev/null 2>&1 && log "prio $t pid $p"
      seen="$seen$p "
    done
  done
  if [ -z "$done_m2" ]; then
    for m in .cache/wave/subs/M2/*/meta.json; do
      python3 -I -c "import json,sys;m=json.load(open(sys.argv[1]));sys.exit(0 if not m.get('selftest') and m['submitted']>'2026-12-16 10:3' else 1)" "$m" || continue
      f=.cache/wave/mq-hold.txt; grep -v '^M2	.*CULPRIT' $f > $f.tmp.r && mv $f.tmp.r $f
      log "M2 resubmitted ($m): CULPRIT hold released"; done_m2=1
    done
  fi
  sleep 20
done
