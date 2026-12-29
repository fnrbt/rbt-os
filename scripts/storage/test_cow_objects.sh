#!/usr/bin/env bash
# CowFs object semantics and a CowFs/CowFs/JFS2 mount under the pinned native
# compiler, alongside the same mounts under .NET. Memory devices only.
set -euo pipefail
cd "$(dirname "$0")/../.."
compiler=${RBTC:-$(tools/build/b path rbtc)}
dotnet fsi --exec scripts/storage/test_vfs_devices.fsx &
mounts=$!
# The result line decides, so a failed run still waits for the other check.
result=$(RBTC_RUN_HEAP_MB=128 "$compiler" --run --define HOST_TEST --define RBT --entry main \
    lib/storage/{BlockClient,SparseRam,BlockGeom,VfsScope,Jfs2,VfsMount,block_tree,CowFs}.fs \
    scripts/storage/CowObjectChecks.fs) || true
printf '%s\n' "$result"
wait "$mounts"
grep -qx 'result 42' <<<"$result"
