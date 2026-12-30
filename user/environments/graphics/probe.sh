#!/usr/bin/env bash
# Builds the native graphics probe in OUT and checks its pixels on a physical GPU.
# usage: RBTC=/absolute/rbtc RBT_GPU_SRC=/absolute/src [RBT_EXTERNAL_HEAP=1] probe.sh OUT
set -euo pipefail
umask 077

fail() { echo "probe.sh: $*" >&2; exit 2; }

[[ $# -eq 1 ]] || fail "usage: probe.sh OUT"
out=$1
[[ $out == /* && -d $out && ! -L $out && -O $out ]] || fail "OUT must be an absolute directory you own"
[[ $(stat -c %a -- "$out") == 700 ]] || fail "OUT must have mode 700"
[[ -z $(ls -A -- "$out") ]] || fail "OUT must be empty"
[[ ${RBTC:-} == /* && -f $RBTC && -x $RBTC ]] || fail "RBTC must be an absolute executable path"
[[ ${RBT_GPU_SRC:-} == /* && -d $RBT_GPU_SRC ]] || fail "RBT_GPU_SRC must be an absolute directory"
heap=()
case ${RBT_EXTERNAL_HEAP-0} in
    0) ;;
    1) heap=(--external-heap) ;;
    *) fail "RBT_EXTERNAL_HEAP must be 0 or 1" ;;
esac
here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)

# Keep tool state and temporaries inside OUT.
export TMPDIR=$out DOTNET_CLI_HOME=$out DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_EnableDiagnostics=0

printf '%s\n' \
    "$here/../Runtime.fs" \
    "$RBT_GPU_SRC/Render/Portable.fs" \
    "$here/Graphics.fs" \
    "$here/ResourceProbe.fs" \
    "$here/Probe.fs" > "$out/sources.txt"
"$RBTC" --shared "${heap[@]}" --target x86_64-linux --define RBT_POSIX --sources-from "$out/sources.txt" -o "$out/Probe.so"

export VK_DRIVER_FILES=${VK_DRIVER_FILES:-/usr/share/vulkan/icd.d/intel_icd.json}
dotnet fsi --quiet --noninteractive -I:"$RBT_GPU_SRC" "$here/Oracle.fsx" "$out/Probe.so"
