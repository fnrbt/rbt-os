#!/bin/bash
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRB3
cd /home/dave/Dev/fsc
until [ -s $S/pinlabel.txt ] && tools/wave/w status 2>/dev/null | grep -qE "^  RB3\.10 +[0-9]" && tools/wave/w status 2>/dev/null | grep -qE "^  $(cat $S/pinlabel.txt | sed 's/\./\\./g') +[0-9]"; do sleep 90; done
PIN=$(cat $S/pinlabel.txt)
D="RB3.12: putS on the [<NoAlloc>] console path under rbt. rbt_prelude.fs declares rbt-only strCharUnchecked (str_char_unchecked, rbt 11503d06, RB2): the UTF-16 code unit at i with no bounds check. rt_str.fs's rbt strByteAt reads code units with it (every index < s.Length), so it neither throws nor allocates. test_base_noalloc_rbt.sh adds putS (with a non-ASCII char) to the NoAllocArg probe. Needs the pin with 11503d06 ($PIN)."
$S/runset.sh RB3.12 $S/strun/rb3-strun.patch RB3.10,$PIN "$D" $S/st_rb312.log 'bash scripts/test_base_noalloc_rbt.sh' 'bash scripts/test_rbt_prelude.sh' 'bash -c "tools/build/b path efi"'
