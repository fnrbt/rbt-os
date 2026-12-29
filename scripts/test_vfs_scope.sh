#!/usr/bin/env bash
# Test the per-process capability-scoped VFS service:
#   1. Host FSI behavioral test of VfsScope (isolation, traversal, RO, quotas,
#      narrow, revoke/retire, backend error atomicity, reopen persistence).
#   2. Host FSI behavioral test of VfsMount (scripts/storage/test_vfs_mount.fsx).
#   3. Host FSI end-to-end test of CowFs volumes on sliced block devices composed
#      by VfsMount (scripts/storage/test_vfs_devices.fsx).
#   4. Host FSI test of scoped documents (scripts/storage/test_vfs_documents.fsx).
#   5. rbtc native CPU-only run of scripts/storage/ScopeDocumentChecks.fs.
#   6. rbtc native kernel-mode compile check (not run) of the OS sources through
#      services/storage/VolumeStore.fs.
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p .cache
work=$(mktemp -d "$PWD/.cache/vfs_scope.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work

dotnet fsi --define:VFS_SCOPE_HOST --exec scripts/test_vfs_scope.fsx
dotnet fsi --exec scripts/storage/test_vfs_mount.fsx
dotnet fsi --exec scripts/storage/test_vfs_devices.fsx
dotnet fsi --exec scripts/storage/test_vfs_documents.fsx

compiler=("${RBTC:-$(B_STORE="${B_STORE:-$PWD/.cache/b}" tools/build/b path rbtc)}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi

# The result line decides; print it before checking so a failure is visible.
result=$("${compiler[@]}" --run --define HOST_TEST --define RBT --entry main \
    lib/storage/VfsScope.fs scripts/storage/ScopeDocumentChecks.fs) || true
printf '%s\n' "$result"
grep -qx 'result 42' <<<"$result"

bash scripts/os_files.sh --compile "$work/contracts" > "$work/files"
mapfile -t layers < <(awk '{print} $1 == "services/storage/VolumeStore.fs" {exit}' "$work/files")
cat > "$work/probe.fs" <<'EOF'
module VfsScopeCompileProbe
open VfsScope
let main () : int64 =
    match RootVolume.mount () with
    | Some volume -> retire (VolumeStore.volumeProvider volume)
    | None -> ()
    0L
EOF
"${compiler[@]}" --kernel --define ADDR64 --define RBT -o "$work/probe.rbo" --entry main \
    os/rbt_prelude.fs "${layers[@]}" "$work/probe.fs"
echo "PASS: VfsScope + JFS FS_PUT_AT compile under rbtc --kernel --define ADDR64 --define RBT"
