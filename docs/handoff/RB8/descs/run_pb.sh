T=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackRB8; cd /home/dave/Dev/fsc
D="$(cat $T/pb_desc.txt)"
A=(RB8.pb $T/ov_pb --after KC,RC.22,RB3.4,RB8 --desc "$D" --test 'bash scripts/check_hw_abstraction.sh --report' --test 'bash scripts/test_boot_rt_hooks.sh')
tools/wave/w selftest "${A[@]}" > $T/st_pb.log 2>&1; echo "rc=$?" >> $T/st_pb.log
if grep -q 'selftest PASS recorded' $T/st_pb.log; then
  tools/wave/w submit "${A[@]}" > $T/sub_pb.log 2>&1; echo "rc=$?" >> $T/sub_pb.log
fi
