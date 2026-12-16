#!/bin/bash
# Symlink shadow of the shared tree with N2's set2 overlay (nic2 hook + rtl8125 harness), for multi.sh runs
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackN2
R=/home/dave/Dev/fsc
O=${OV:-$S/set2}
X=${X:-$S/shadow}
rm -rf $X; mkdir -p $X/fakenic/multi $X/fakenic/NativeRtl8125 $X/fakenic/rtl8125
for e in $R/* $R/.cache; do n=$(basename $e); [[ $n = fakenic ]] || ln -s $e $X/$n; done
for e in $R/fakenic/*; do n=$(basename $e); [[ $n = multi || $n = runs || $n = rtl8125 || $n = NativeRtl8125 ]] || ln -s $e $X/fakenic/$n; done
mkdir -p $X/fakenic/runs
for e in $R/fakenic/multi/*; do [[ -d $O/fakenic/multi/$(basename $e) ]] || ln -s $e $X/fakenic/multi/$(basename $e); done
for o in $O/fakenic/multi/*; do
    n=$(basename $o); mkdir -p $X/fakenic/multi/$n
    [[ -d $R/fakenic/multi/$n ]] && for e in $R/fakenic/multi/$n/*; do ln -s $e $X/fakenic/multi/$n/$(basename $e); done
    for e in $o/*; do ln -sf $e $X/fakenic/multi/$n/$(basename $e); done
done
for e in $R/fakenic/rtl8125/*; do [[ $(basename $e) = harness ]] || ln -s $e $X/fakenic/rtl8125/$(basename $e); done
mkdir -p $X/fakenic/rtl8125/harness
for e in $R/fakenic/rtl8125/harness/*; do ln -s $e $X/fakenic/rtl8125/harness/$(basename $e); done
[[ -d $O/fakenic/rtl8125/harness ]] && for e in $O/fakenic/rtl8125/harness/*; do ln -sf $e $X/fakenic/rtl8125/harness/$(basename $e); done
ln -s $S/out $X/fakenic/NativeRtl8125/out
echo $X
