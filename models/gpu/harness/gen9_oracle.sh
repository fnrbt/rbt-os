#!/usr/bin/env bash
# Run the strict Linux and OS probes, or compare two existing multi runs.
set -euo pipefail
root=$(cd "$(dirname "$0")/../../.." && pwd)
case $# in
    0)
        base=${WORKDIR:-$root/models/gpu/runs/gen9-$(date +%m%d-%H%M%S)-$$}
        mkdir -p "$base"
        base=$(cd "$base" && pwd)
        linux=$base/mesa
        native=$base/gt
        multi=$root/harness/multi/multi.sh
        WORKDIR=$linux bash "$multi" --mode linux --require-all 'mesa:,platform=kbl'
        WORKDIR=$base/gem bash "$multi" --mode linux --require-all gem:kbl
        WORKDIR=$native bash "$multi" --mode os --require-all gt:platform=kbl
        WORKDIR=$base/compose bash "$multi" --mode os --require-all gt:platform=kbl,compose
        ;;
    2) linux=$1; native=$2 ;;
    *) echo "usage: $0 [LINUX_MESA_RUN OS_GT_RUN]" >&2; exit 2 ;;
esac
dotnet run --project "$root/models/gpu/harness/Gen9Oracle" -- "$(realpath "$linux")" "$(realpath "$native")"
