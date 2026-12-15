#!/bin/bash
# efi.sh: sync overlay into tree, build the OS EFI from the tree (b, cached); prints EFI path
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackJ3
python3 $S/tools/mktree.py $S/tree >/dev/null
cd $S/tree
B_ROOT=$S/tree B_STORE=/home/dave/Dev/fsc/.cache/b /home/dave/Dev/fsc/tools/build/b path efi > $S/efi.out 2>&1
rc=$?
echo "rc=$rc"
tail -3 $S/efi.out
