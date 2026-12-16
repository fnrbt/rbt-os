T=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRB8; cd /home/dave/Dev/fsc
D="$(cat $T/s2_desc.txt)"
A=(RB8.s2 $T/ov_s2 --after RB7.11,RB7.13,RB8.s5,RC.26 --desc "$D" --test 'bash scripts/check_hw_abstraction.sh --report' --test 'bash -c "tools/build/b path efi"' --test 'bash scripts/test_boot_pci.sh' --test 'SMP=4 bash scripts/test_boot_memmap.sh')
tools/wave/w selftest "${A[@]}" > $T/st_s2.log 2>&1; echo "rc=$?" >> $T/st_s2.log
if grep -q 'selftest PASS recorded' $T/st_s2.log; then
  tools/wave/w submit "${A[@]}" > $T/sub_s2.log 2>&1; echo "rc=$?" >> $T/sub_s2.log
fi
