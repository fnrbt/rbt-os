#!/usr/bin/env bash
# Test the per-process capability-scoped VFS service:
#   1. Host FSI behavioral test (isolation, traversal, RO, quotas, narrow,
#      revoke/retire, backend error atomicity, reopen persistence).
#   2. rbtc native kernel-mode compile check for os/vfs_scope.fs + os/jfs.fs.
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p .cache
work=$(mktemp -d "$PWD/.cache/vfs_scope.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work

dotnet fsi --define:VFS_SCOPE_HOST --exec scripts/test_vfs_scope.fsx

compiler=("${RBTC:-$(B_STORE="${B_STORE:-$PWD/.cache/b}" tools/build/b path rbtc)}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi

mapfile -t layers < <(awk 'NF && $1 !~ /^#/ {print $1} $1 == "os/vfs_scope.fs" {exit}' os/files.txt)
cat > "$work/probe.fs" <<'EOF'
module VfsScopeCompileProbe
open VfsScope
let main () : int64 =
    let store = jfsStore 0 0
    let p = createProvider store
    retire p
    0L
EOF
"${compiler[@]}" --kernel --define ADDR64 --define RBT -o "$work/probe.rbo" --entry main \
    os/rbt_prelude.fs "${layers[@]}" "$work/probe.fs"
echo "PASS: VfsScope + JFS FS_PUT_AT compile under rbtc --kernel --define ADDR64 --define RBT"
