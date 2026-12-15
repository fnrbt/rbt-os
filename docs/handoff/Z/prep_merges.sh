#!/usr/bin/env bash
# prep_merges.sh: after commit_series.sh ran in the shared tree, build the amd
# merge + gpu import on top of the shared master in a fresh scratch clone
# (trackZ/exec).  The shared tree is only read (fetch).  Result: branch
# `consolidated` in trackZ/exec, to be ff-merged into the shared tree.
set -euo pipefail
S=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackZ
rm -rf "$S/exec"
git clone -q /home/dave/Dev/fsc "$S/exec"
cd "$S/exec"
git checkout -q -b consolidated origin/master
git fetch -q origin amd:amd
ZTMP="$S" bash "$S/merge_amd.sh" "$S/exec" amd
git fetch -q "$S/gpu-import" main:gpu-import
git merge -q --allow-unrelated-histories --no-ff gpu-import -F - <<'EOF'
Import the GPU kernel compiler (../gpu) with history into gpu/

Brings /home/dave/Dev/gpu (F# GPU kernel compiler: AMD GCN3, Intel Gen12,
SPIR-V/GLSL backends, ISA emulators) into this repo under gpu/.  History is
rewritten to the gpu/ prefix: its 9 commits plus one commit holding its
uncommitted Intel Gen12 backend work (src/Intel, IntelBackend, GKP, the Mesa
brw corpus).  The gpu_pin fingerprint of gpu/ equals the one of ../gpu at
import time (64fc5cb5...).  ../gpu itself is left untouched.

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>
EOF
bash "$S/../trackG4/comp/ov/scripts/gpu_pin.sh" "$S/exec/gpu"
git log --oneline -3
