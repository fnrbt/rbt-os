#!/usr/bin/env bash
# waits for V10/V8/V13 selftests (background task outputs), submits each on PASS; V11 selftest+submit after V10
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackV; T=/home/dave/.cache/tmp/claude-1000/-home-dave-Dev-fsc/18f4af08-8649-4182-a90b-c61f971d1e7e/tasks; W=/home/dave/Dev/fsc/tools/wave/w
cd /home/dave/Dev/fsc
log() { echo "[$(date +%T)] $*" >> $S/chainV.out; }
waitout() { while ! grep -q "selftest PASS recorded\|^FAIL\|REFUSED\|does not compose\|Error\|error" $1 2>/dev/null; do sleep 30; done; grep -q "selftest PASS recorded" $1; }
sub() { # name outfile patch after desc test
  if waitout $2; then log "$1 selftest PASS; submitting"; $W submit $1 - --patch $3 --after $4 --desc "$(cat $5)" --test "$6" >> $S/chainV.out 2>&1; log "$1 submit rc=$?"; return 0
  else log "$1 selftest FAILED (see $2)"; return 1; fi }
( if sub V10 $S/v10.selftest2.out $S/v10full.patch RC.4,V6,RB7.2,U4 $S/v10.desc "bash scripts/storage/test_vscsi.sh pc q35"; then
    log "V11 selftest start"
    $W selftest V11 - --patch $S/v11.patch --after V10 --desc "$(cat $S/v11.desc)" --test "bash scripts/storage/test_vscsi.sh pc q35" > $S/v11.selftest.out 2>&1
    sub V11 $S/v11.selftest.out $S/v11.patch V10 $S/v11.desc "bash scripts/storage/test_vscsi.sh pc q35"
  fi ) &
( if waitout $S/v10.selftest2.out; then
    while ! $W status 2>&1 | grep -q "^  V10 "; do sleep 30; done
    log "V13 selftest start"
    $W selftest V13 - --patch $S/v13.patch --after RB7.7,U4,E,V6,V10 --desc "$(cat $S/v13.desc)" --test "bash scripts/storage/test_storage.sh q35-nvme q35-rawfat q35-jfs" --test "bash scripts/storage/test_vscsi.sh pc q35" > $S/v13.selftest.out 2>&1
    if grep -q "selftest PASS recorded" $S/v13.selftest.out; then
      log "V13 selftest PASS; submitting"
      $W submit V13 - --patch $S/v13.patch --after RB7.7,U4,E,V6,V10 --desc "$(cat $S/v13.desc)" --test "bash scripts/storage/test_storage.sh q35-nvme q35-rawfat q35-jfs" --test "bash scripts/storage/test_vscsi.sh pc q35" >> $S/chainV.out 2>&1; log "V13 submit rc=$?"
    else log "V13 selftest FAILED (see $S/v13.selftest.out)"; fi
  fi ) &
wait; log done
