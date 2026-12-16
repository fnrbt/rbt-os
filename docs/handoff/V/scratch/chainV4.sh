#!/usr/bin/env bash
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackV; W=/home/dave/Dev/fsc/tools/wave/w
cd /home/dave/Dev/fsc
log() { echo "[$(date +%T)] $*" >> $S/chainV34.out; }
while ! grep -q "selftest PASS recorded\|^FAIL\|REFUSED\|does not compose" $S/v4re.selftest.out 2>/dev/null && pgrep -f "selftest V4 - --patch" >/dev/null; do sleep 30; done
if grep -q "selftest PASS recorded" $S/v4re.selftest.out; then
  log "V4 PASS; resubmitting"; $W submit V4 - --patch $S/v4re2.patch --replace --after M2,V3 --desc "$(cat $S/v4re.desc)" --test "bash scripts/storage/test_storage.sh" >> $S/chainV34.out 2>&1; log "V4 submit rc=$?"
else log "V4 selftest FAILED"; fi
