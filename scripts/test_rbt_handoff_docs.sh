#!/bin/bash
# Claim for RC.9: the rbt switch handoff docs are present and carry their key sections.
set -e
f=docs/handoff/RBT/OS_TRACKS.txt; p=docs/handoff/RBT/PLAN.txt
for s in "FREEZE" "NATIVE ENTRY CONTRACT" "INT32 PORT OWNERSHIP" "MODULE-LEVEL STATE" "S-GATE STATUS" "INT32 REPORT"; do
  grep -q "$s" "$f" || { echo "FAIL: $f lacks $s"; exit 1; }
done
grep -q "Gates: S1" "$p" || { echo "FAIL: $p lacks the gates"; exit 1; }
echo "PASS: rbt handoff docs"
