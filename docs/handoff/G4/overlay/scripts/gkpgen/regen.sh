#!/usr/bin/env bash
# scripts/gkpgen/regen.sh [--write]: rebuild the compositor GPU kernels from
# gpu/ (pinned), re-run their EU-emulator checks against the CPU reference,
# and diff the result with the checked-in os/gkp_comp.fs (track G4).
#   --write  replace os/gkp_comp.fs (and its pin) instead of diffing.
# Local-only (needs gpu/; not remote-pool eligible).  gpu/ is never
# written: the build uses --artifacts-path under .cache/gkpgen and, when
# tools/build/b provides one, a read-only snapshot copy of gpu/.
# Env: GKPGEN_CASES (default 40), B_GPU_DIR (gpu/ location).
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"
GPU="$(realpath "${B_GPU_DIR:-$ROOT/gpu}")"
OUT="$ROOT/os/gkp_comp.fs"
WORK="$ROOT/.cache/gkpgen"
WRITE=0; [[ "${1:-}" == "--write" ]] && WRITE=1
mkdir -p "$WORK"
# a fresh work dir per run, removed on exit: concurrent runs (other trees'
# selftests) must not share build output or the generated file
WORK="$(mktemp -d "$WORK/run.XXXXXX")"
trap 'rm -rf "$WORK"' EXIT

[[ -f "$GPU/src/Gpu.fsproj" ]] || { echo "regen: FAIL: no gpu/ sources at $GPU"; exit 1; }
read -r head fp < <(scripts/gpu_pin.sh "$GPU")
# The pin records which gpu/ state the kernels were generated from.  gpu/
# changes that do not alter the kernels (other backends, docs, tests) must not
# fail this check, so a fingerprint mismatch is only reported; the verdict is
# whether the regenerated kernels (everything but the pin line) are identical.
want_fp=$(sed -n 's|^// gpu-fingerprint: ||p' "$OUT")
if [[ $WRITE == 0 && "$fp" != "$want_fp" ]]; then
    echo "regen: note: gpu/ fingerprint $fp differs from the pin $want_fp; comparing kernels"
fi
# gpu/ files outside bin/obj, and our own (Debug) build output dirs inside it
list_gpu() { (cd "$GPU" && find . -path ./.git -prune -o -type f -printf '%p %T@ %s\n' |
              grep -v -E '/(bin|obj)/' ; find . -path ./.git -prune -o -path '*/Debug/*' -printf '%p %T@ %s\n') | LC_ALL=C sort; }
list_before=$(list_gpu | sha256sum)

# Prefer b's read-only snapshot of gpu/ at this fingerprint.
SRC="$GPU"
if snap=$(tools/build/b gpu-pin --snapshot 2>/dev/null) && [[ -n "$snap" ]]; then
    read -r shead sfp sdir <<<"$snap"
    if [[ "$sfp" == "$fp" && -d "$sdir/src" ]]; then SRC="$sdir"; fi
fi
echo "regen: gpu/ head $head fingerprint $fp (building from $SRC)"
B_REMOTE_BUILD=off tools/build/dn build scripts/gkpgen/GkpGen.fsproj -c Debug --artifacts-path "$WORK/art" \
    -p:GpuRoot="$SRC" -nodeReuse:false -v:q -nologo > "$WORK/build.log" 2>&1 \
    || { tail -40 "$WORK/build.log"; echo "regen: FAIL: build failed: gkpgen"; exit 1; }
dotnet "$WORK/art/bin/GkpGen/debug/GkpGen.dll" "$WORK/gkp_comp.fs" "$fp" "${GKPGEN_CASES:-40}"

read -r head2 fp2 < <(scripts/gpu_pin.sh "$GPU")
list_after=$(list_gpu | sha256sum)
if [[ "$fp2" != "$fp" || "$list_after" != "$list_before" ]]; then
    echo "regen: FAIL: gpu/ changed during the run (pin/file listing)"; exit 1
fi
if [[ $WRITE == 1 ]]; then
    cp "$WORK/gkp_comp.fs" "$OUT.tmp" && mv "$OUT.tmp" "$OUT"
    echo "regen: wrote $OUT"
elif ! diff -q <(grep -v '^// gpu-fingerprint: ' "$WORK/gkp_comp.fs") <(grep -v '^// gpu-fingerprint: ' "$OUT") >/dev/null; then
    diff <(grep -v '^// gpu-fingerprint: ' "$WORK/gkp_comp.fs") <(grep -v '^// gpu-fingerprint: ' "$OUT") | head -5 | cut -c1-200
    echo "regen: FAIL: os/gkp_comp.fs differs from the kernels regenerated from gpu/ ($fp)"
    echo "  (if the gpu/ change is intended: scripts/gkpgen/regen.sh --write, re-run test_os_gk.sh)"; exit 1
else
    echo "regen: PASS: os/gkp_comp.fs is reproducible from gpu/ $head ($fp)"
fi
