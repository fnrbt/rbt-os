#!/bin/bash
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRB3
cd /home/dave/Dev/fsc; until tools/wave/w status 2>/dev/null | grep -qE "^  RC\.29 +[0-9]"; do sleep 90; done
echo "RC.29 seen: $(ls /home/dave/Dev/fsc/.cache/wave/subs/RC.29)" > $S/st_rb36.log.head
D36="RB3.6: real guard pages under every rbt proc stack and AP CPU stack: rtSpawn/startCpu unmap the page below the stack with RC.29's pageGuardP; rtProcReap maps it again write-back BEFORE freeing (RC-SHOOTDOWN). The stack canary stays as the backup."
$S/runset.sh RB3.6 $S/guard3/rb3-guard.patch RB3.8,RC.29 "$D36" $S/st_rb36.log 'bash scripts/test_rt_rbt.sh' 'bash -c "tools/build/b path efi"'
