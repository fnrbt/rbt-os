#!/usr/bin/env bash
# V8 smp4 investigation: after both EFIs build, run q35-nvme-smp4 twice each (v8b, then base), logs kept in runs/v8inv
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackV
while pgrep -f "bld.sh $S/ct3" >/dev/null || pgrep -f "selftest V[34] - --patch" >/dev/null; do sleep 30; done
mkdir -p $S/runs/v8inv; cd /home/dave/Dev/fsc
for r in 1 2; do for e in v8b v8base2; do
  [ -s $S/tmp/$e.efi ] || { echo "$e: no efi" >> $S/runs/v8inv/out.txt; continue; }
  echo "== $e run $r $(date +%T)" >> $S/runs/v8inv/out.txt
  ROOT=/home/dave/Dev/fsc WORKDIR=$S/runs/v8inv/$e.$r B_PIN_EFI=$S/tmp/$e.efi bash scripts/storage/test_storage.sh q35-nvme-smp4 >> $S/runs/v8inv/out.txt 2>&1
done; done
echo "done $(date +%T)" >> $S/runs/v8inv/out.txt
