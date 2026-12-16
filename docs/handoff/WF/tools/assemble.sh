#!/usr/bin/env bash
# tree = base6 (shared + pending chain incl. WF1, composed by w selftest) + WF dev files
set -euo pipefail
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackWF
rm -rf $S/tree; mkdir -p $S/tree
B=${BASE:-$S/base7}
cp -r $B/os $B/fakenic $B/fakegpu $S/tree/
cp $S/dev/os/*.fs $S/tree/os/
cd $S/tree/os
python3 - <<'PY'
s=open('files.txt').read()
if 'os/mt7922.fs' not in s: s=s.replace("os/iwl.fs\n","os/iwl.fs\nos/mt7922.fs\n",1)
if 'os/wpa.fs' not in s: s=s.replace("os/wlan.fs\n","os/wlan.fs\nos/wpa.fs\n",1)
open('files.txt','w').write(s)
PY
grep -n "wifi\|wlan\|wpa\|iwl\|mt7922" files.txt; grep -n "wifiBoot" kernel.fs
