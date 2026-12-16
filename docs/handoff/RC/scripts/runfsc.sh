#!/bin/bash
export TMPDIR=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRC/tmpdir
for t in "$@"; do b=$(basename $t .fsx); ( /usr/bin/time -f '%e s %M KB' timeout 300 /home/dave/Dev/fsc/.cache/b/builds/fsc/5c60d58c31a47dff5601/out/fsc $t ) > /home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRC/fscout/$b.out 2>&1; echo "$b rc=$?"; done
