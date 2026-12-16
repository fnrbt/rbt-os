#!/bin/bash
# tools/rbtcov/run.sh RBT FSC OUTDIR [harness args...]
# Build the coverage harness against an rbt-compiler source tree and run it once over FSC/os.
#   RBT = an rbt-compiler checkout/worktree, or "pin" for the commit in FSC/tools/build/rbt.pin
#         (exported read-only with git archive from ../rbt-compiler; never a checkout).
# The harness is built outside the source tree (candidate trees are read-only): in
# ${RBTCOV_CACHE:-FSC/.cache/rbtcov}/build. Never /tmp.
set -o pipefail
H=$(cd "$(dirname "$0")" && pwd); RBT=$1; FSC=$(cd "$2" && pwd); OUT=$3; shift 3
CACHE=${RBTCOV_CACHE:-$FSC/.cache/rbtcov}
mkdir -p "$OUT" "$CACHE"
if [ "$RBT" = pin ]; then
  C=$(awk 'NF{print $1; exit}' "$FSC/tools/build/rbt.pin" 2>/dev/null) || true
  [ -n "$C" ] || { echo "rbtcov: no tools/build/rbt.pin in $FSC"; exit 2; }
  REPO=${B_RBT_DIR:-$(dirname "$FSC")/rbt-compiler}
  RBT=$CACHE/rbt-$C
  if [ ! -f "$RBT/.complete" ]; then
    rm -rf "$RBT"; mkdir -p "$RBT"
    git -C "$REPO" archive --format=tar "$C" -- Directory.Build.props Directory.Build.targets rbtc compiler 2>/dev/null | tar -x -C "$RBT" || { echo "rbtcov: git archive $C failed"; exit 2; }
    touch "$RBT/.complete"
  fi
fi
RBT=$(cd "$RBT" && pwd)
B=$CACHE/build
mkdir -p "$B"
cp "$H/Program.fs" "$H/Cov.fsproj" "$B/"
cd "$B"
/usr/bin/time -f "BUILD RSS %M KB %e s" dotnet build Cov.fsproj -c Release -p:RbtRoot=$RBT -nodeReuse:false -p:RestoreSources="https://api.nuget.org/v3/index.json" 2>&1 | grep -E " error |BUILD RSS|Error\(s\)" | sort -u | head -20
DLL=$B/bin/Release/net10.0/Cov.dll
[ -f "$DLL" ] || exit 1
echo "$DLL" > "$CACHE/harness.path"
JS_FSHARP_TYPED_COLLECT_GAPS=1 /usr/bin/time -f "RUN RSS %M KB %e s" timeout 3600 dotnet "$DLL" "$FSC" "$OUT" "$@" 2>&1 | grep -vE "^\[(compile|gc|jit|lower|cps-precfg)|^   at " | tee "$OUT/run.log" | tail -80
