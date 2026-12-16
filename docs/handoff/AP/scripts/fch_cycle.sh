#!/bin/bash
# rebuild fakefch native from the overlay tree, run Core tests, then Linux multi runs
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackAP
QB=${QB:-/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackQ/p13/bin/qemu-system-x86_64}
python3 -I $S/scripts/mktree.py /home/dave/Dev/fsc $S/overlay $S/full >/dev/null
cd $S/full
out=$(B_ROOT=$S/full B_REMOTE=auto /home/dave/Dev/fsc/tools/build/b path native:fakefch/Native 2>$S/native.err) || { echo "NATIVE FAIL"; grep -E "error" $S/native.err | sed 's|.*/src/||; s| \[/home.*||' | sort -u | head -20; exit 1; }
so=$(echo "$out" | tail -1); echo "so=$so"
rsync -a --delete --exclude bin --exclude obj $S/overlay/fakefch/ $S/tree/fakefch/
/home/dave/Dev/fsc/tools/build/b slot --remote-ok --tag "AP fakefch tests" -- bash -c "cd $S/tree/fakefch/Core/Tests && dotnet run -c Release -nodeReuse:false 2>&1 | tail -60" > $S/tests.out 2>&1
grep -E "FAIL|PASS \(" $S/tests.out | head -20
for run in ${RUNS:-picasso:q35 cezanne:pc picasso,shared:q35}; do
    arg=${run%%:*}; mach=${run##*:}; w=$S/runs/c-${arg//,/-}-$mach; rm -rf $w
    QEMU_BIN=$QB MACHINE=$mach FAKEFCH_SO=$so WORKDIR=$w timeout 900 bash harness/multi/multi.sh --mode linux --machine $mach amdfch:$arg > $w.out 2>&1
    echo "== $arg $mach: $(grep -E 'amdfch ' $w.out | tail -1)"
    [ -f $w/linux/amdfch/verdict.txt ] && grep FAIL $w/linux/amdfch/verdict.txt | cut -c1-300
done
