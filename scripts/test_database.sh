#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
for check in test_block_tree test_database storage/test_app_disk; do
    dotnet fsi --define:HOST_TEST --exec "scripts/$check.fsx"
done
compiler=${RBTC:-$(tools/build/b path rbtc)}
result=$(RBTC_RUN_HEAP_MB=128 "$compiler" --run --define HOST_TEST --entry main \
    os/cap_rpc.fs services/storage/{block_lease,block_pool}.fs os/{user_process,shm,chan}.fs \
    services/storage/block_cap.fs user/home/AppStorage.fs lib/storage/{BlockClient,block_tree}.fs \
    lib/database/database.fs user/apps/pkg_notes/ProfileDatabase.fs services/storage/DatabaseAdapter.fs \
    scripts/DatabaseChecks.fs)
printf '%s\n' "$result"
grep -qx 'result 42' <<<"$result"
