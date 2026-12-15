#!/bin/bash
# os/files.txt + os/kernel.fs hook for the HDA driver, as a diff vs the shared tree
A=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackA; R=/home/dave/Dev/fsc
T=$A/tmp/ospatch; rm -rf $T; mkdir -p $T/os
sed 's|^os/igc_test.fs$|os/igc_test.fs\nos/hda.fs\nos/hda_test.fs|' $R/os/files.txt > $T/os/files.txt
python3 - $R/os/kernel.fs $T/os/kernel.fs <<'PY'
import sys
s=open(sys.argv[1]).read()
o='igcBoot ()\n'
assert s.count(o)==1
s=s.replace(o,o+'\n// --- Intel HD Audio (os/hda.fs): controller-owner proc + test client ---\nhdaBootAll ()\n')
open(sys.argv[2],'w').write(s)
PY
cd $R && { diff -u --label a/os/files.txt --label b/os/files.txt os/files.txt $T/os/files.txt; diff -u --label a/os/kernel.fs --label b/os/kernel.fs os/kernel.fs $T/os/kernel.fs; } > $A/handoff/os-hda-hooks.patch
cat $A/handoff/os-hda-hooks.patch
