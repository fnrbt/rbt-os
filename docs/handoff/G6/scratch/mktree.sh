#!/usr/bin/env bash
# symlink farm of the shared tree with ov/ dirs substituted (real files)
set -e
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackG6
R=/home/dave/Dev/fsc
T=$S/tree
rm -rf $T; mkdir -p $T $T/fakegpu
for e in $R/* $R/.cache $R/.git; do b=$(basename $e); [ "$b" = fakegpu ] && continue; ln -s $e $T/$b; done
for e in $R/fakegpu/* $R/fakegpu/.gitignore; do b=$(basename $e); [ -e $S/ov/fakegpu/$b ] && continue; ln -s $e $T/fakegpu/$b; done
for d in Core Native harness; do ln -s $S/ov/fakegpu/$d $T/fakegpu/$d; done
