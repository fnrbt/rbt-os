#!/usr/bin/env bash
# small_paths.sh REPO: replace the 3 hardcoded /home/dave/Dev/fsc paths (staged, no commit)
set -euo pipefail; cd "$1"
sed -i 's|    let seed = "/home/dave/Dev/fsc/fakegpu/harness/reference/seed_gop_1024x768.json"|    let seed = System.IO.Path.Combine(__SOURCE_DIRECTORY__, "../../harness/reference/seed_gop_1024x768.json")|' fakegpu/Core/Tests/Tests.fs
sed -i 's#^\[\[ -x "\$ROOT/scripts/run_fake_gpu_vfio_user.sh" \]\] || ROOT=/home/dave/Dev/fsc#[[ -x "$ROOT/scripts/run_fake_gpu_vfio_user.sh" ]] || { echo "accept_modeset: cannot find the repo root (set ROOT)" >\&2; exit 2; }#' fakegpu/harness/accept_modeset.sh
sed -i 's#REPO="\${REPO:-\$ROOT}"; \[\[ -d "\$REPO/fakegpu/qemu" \]\] || REPO=/home/dave/Dev/fsc#REPO="${REPO:-$ROOT}"; [[ -d "$REPO/fakegpu/qemu" ]] || { echo "run_mt7922: no fakegpu/qemu under $REPO (set REPO)" >\&2; exit 2; }#' fakewifi/Mt7922/harness/run_mt7922.sh
left=$(git grep -n '/home/dave/Dev/fsc' -- fakegpu/Core fakegpu/harness/*.sh fakewifi/Mt7922/harness || true); [[ -z "$left" ]] || { echo "LEFT: $left"; exit 1; }
git add fakegpu/Core/Tests/Tests.fs fakegpu/harness/accept_modeset.sh fakewifi/Mt7922/harness/run_mt7922.sh
