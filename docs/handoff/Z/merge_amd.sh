#!/usr/bin/env bash
# merge_amd.sh REPO [AMDREF]: merge branch amd (with history) into the current
# branch.  The 6 add/add conflicts are files that master's tree copied from
# an early state of amd and then developed further (Intel i915 work); amd kept
# adding AMD-only paths.  Resolve each with a real 3-way merge whose base is
# the amd commit that first added them (3003d3c): verified conflict-free.
# .gitignore: keep ours (the new root ignore already covers amd's entries).
set -euo pipefail
W="$(mktemp -d "${ZTMP:-/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackZ}/mamd.XXXX")"
R="$1"; AMD="${2:-amd}"; BASE=3003d3c
cd "$R"
git merge --no-ff --no-commit "$AMD" || true
git checkout --ours -- .gitignore && git add .gitignore
for f in docs/fake_gpu_qemu.md scripts/drm_kms_probe.c scripts/fake_gpu_vfio_user.py \
         scripts/probe_linux_gpu_vfio_user.sh scripts/run_fake_gpu_ivshmem.sh \
         scripts/run_fake_gpu_vfio_user.sh; do
    git show "HEAD:$f"  > "$W/m.ours"
    git show "$BASE:$f" > "$W/m.base"
    git show "$AMD:$f"  > "$W/m.theirs"
    if ! git merge-file -p "$W/m.ours" "$W/m.base" "$W/m.theirs" > "$W/m.merged"; then
        echo "UNEXPECTED conflict in $f"; exit 1
    fi
    # keep the working-tree file's mode (git show loses it)
    cat "$W/m.merged" > "$f"
    git add "$f"
done
python3 -I -c 'import ast,sys; ast.parse(open(sys.argv[1]).read())' scripts/fake_gpu_vfio_user.py
bash -n scripts/probe_linux_gpu_vfio_user.sh scripts/run_fake_gpu_vfio_user.sh scripts/run_fake_gpu_ivshmem.sh
git commit -q -F - <<'EOF'
Merge branch 'amd': AMD GPU compute-dispatch work from ../fsc-amd

Brings in the 8 commits on amd after 850fb6f (AMD vfio-user backend + Linux
amdgpu probe: VM walker, KFD, MSI-X, 256 MB VRAM, CS round-trip, compute
DISPATCH_DIRECT/INDIRECT decode, dispatch dumps with kernarg buffers, the
dispatch inspector and its format spec, AMD roadmap).

master had copied the shared vfio-user scripts from an early amd state and
extended them for Intel i915; resolved as 3-way merges against 3003d3c (the
amd commit that added them), which apply cleanly: the Python backend gains
only the AMD dispatch decoder and its two --amdgpu-* options, the probe
script gains the matching env knobs.  .gitignore: ours.

amd's uncommitted compiler/os changes in ../fsc-amd are not part of this:
they are already contained in (or deliberately superseded by) master.

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>
EOF
git log --oneline -1
rm -rf "$W"
