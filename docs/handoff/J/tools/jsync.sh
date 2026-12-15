#!/usr/bin/env bash
# jsync.sh: refresh .cache/J-os from shared os/ except J's in-flight files; rebuild the file list.
# In-flight files: NOTE when shared moved past the base copy in trackJ/base/ (merge needed).
cd /home/dave/Dev/fsc || exit 2
B=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackJ/base
MINE=" gpu_intel.fs gpu_drv.fs gfx.fs kernel.fs ap.fs gpu_virtio.fs gpu_amd.fs gpu_main.fs gpu_disp.fs gpu_comp.fs comp_proto.fs "
HOLD=" $(cat /home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackJ/hold.txt 2>/dev/null) "
for p in os/*.fs; do b=$(basename $p)
    [[ "$HOLD" == *" $b "* ]] && { cmp -s $p .cache/J-os/$b || echo "HELD $b (local patch of another track)"; continue; }
    if [[ "$MINE" == *" $b "* ]]; then [[ -f $B/$b ]] && { cmp -s $p $B/$b || echo "NOTE: shared $b moved past the base copy (merge needed)"; }; continue; fi
    cmp -s $p .cache/J-os/$b || { cp -p $p .cache/J-os/$b; echo "synced $b"; }
done
LIST=os/files.txt; [[ -f .cache/J-B/os/files.txt ]] && { LIST=.cache/J-B/os/files.txt; cmp -s <(grep -v '^ *#' os/files.txt | grep -v 'gpu_disp\|gfx.fs\|gpu_comp\|gpu_main') <(grep -v '^ *#' $LIST | grep -v 'gpu_disp\|gfx.fs\|gpu_comp\|gpu_main') || echo "NOTE: shared os/files.txt changed (merge into .cache/J-B/os/files.txt)"; }
grep -v '^ *#' $LIST | grep . | sed 's|^os/|.cache/J-os/|' | tr '\n' ' ' > .cache/J-os.files
