#!/usr/bin/env bash
# Usage: RBTC=/absolute/path/to/mixed/rbtc bash scripts/env-library/run.sh {elf|pe|both} OUT
#
# Opt-in experiment: compiles Environment.fs once per selected target, then
# runs that target's own checks (elf/run.sh, pe/run.sh). OUT is private scratch
# and must not already contain a selected target's directory. The compiler is
# always explicit: there is no fallback, and the toolchain pin is not touched.
#
# Intended lifetime contract (design intent, not implemented beyond this
# experiment): each environment (POSIX or NT) has one canonical F# library,
# rooted by the application or loader for the life of the process. Logical
# names may close and reopen independently of it. The final unload/reload
# probes exercise teardown only; they are not a supported usage pattern.
set -euo pipefail

die() { echo "env-library: $*" >&2; exit 1; }

usage='usage: RBTC=/absolute/path/to/mixed/rbtc bash run.sh {elf|pe|both} OUT'
[[ $# -eq 2 && -n $2 ]] || die "$usage"

case $1 in
    elf|pe) targets=("$1") ;;
    both) targets=(elf pe) ;;
    *) die "$usage" ;;
esac

RBTC=${RBTC:-}
[[ $RBTC == /* && -f $RBTC && -x $RBTC ]] || die "RBTC must be an absolute path to an executable"
export RBTC

here=$(CDPATH='' cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
mkdir -p -- "$2"
out=$(CDPATH='' cd -- "$2" && pwd -P)

# Claim every target directory before compiling; mkdir fails if one exists.
for target in "${targets[@]}"; do
    mkdir -- "$out/$target"
done

compiler=$(readlink -f -- "$RBTC")
echo "env-library: compiler $compiler"
sha256sum -- "$compiler"
compiler_dir=$(dirname -- "$compiler")
for compiler_dll in "$compiler_dir"/rbtc.dll "$compiler_dir"/Compiler*.dll; do
    if [[ -f $compiler_dll ]]; then
        sha256sum -- "$compiler_dll"
    fi
done
sha256sum -- "$here/Environment.fs" "$here/exports.tsv"

for target in "${targets[@]}"; do
    case $target in
        elf) triple=x86_64-linux library=librbtx_posix.so.1 ;;
        pe) triple=x86_64-windows library=rbtx_nt.dll ;;
    esac
    "$RBTC" --shared --target "$triple" -o "$out/$target/$library" "$here/Environment.fs"
    sha256sum -- "$out/$target/$library"
    bash "$here/$target/run.sh" "$out/$target"
    echo "env-library: PASS $target ($triple)"
done
