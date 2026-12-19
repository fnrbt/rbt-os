#!/usr/bin/env bash
# Native compiler regressions: each case returns zero only when its assertions pass.
set -u
if (( $# > 1 )); then
    echo "usage: $0 [case-name]" >&2
    exit 2
fi
selector=${1:-}
matched=0
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
rbtc=${B_PIN_RBTC:-${RBTC:-}}
if [[ ! -x "$rbtc" || "$rbtc" != /* ]]; then
    echo 'regress: B_PIN_RBTC or RBTC must name the pinned compiler' >&2
    exit 1
fi
workbase=${TMPDIR:-"$root/.cache/rbt-regress"}
mkdir -p "$workbase"
work=$(mktemp -d "$workbase/rbt-regress.XXXXXXXX") || exit 1
trap 'rm -rf "$work"' EXIT
export TMPDIR="$work"
status=0
run() {
    local file=$1 arg=$2 name=$3 group=${4:-$3} out="$work/rbt-$3.out"
    [[ -z "$selector" || "$selector" == "$name" || "$selector" == "$group" ]] || return 0
    matched=1
    if "$root/tools/build/b" slot -- "$rbtc" --run --arg "$arg" "$root/harness/rbt/$file" >"$out" 2>&1 &&
       [[ $(grep -cx 'result 0' "$out") == 1 ]]; then
        echo "PASS $name"
    else
        echo "FAIL $name" >&2
        cat "$out" >&2
        status=1
    fi
}
run calls.fs 0 calls
run cml.fs 0 cml
run obj.fs 0 obj
if [[ -z "$selector" || "$selector" == obj ]]; then
    printf '#load @"%s/harness/rbt/obj.fs"\nexit (CounterObject.main 0)\n' "$root" > "$work/object.fsx"
    "$root/tools/build/b" slot -- dotnet fsi --exec "$work/object.fsx" || status=1
fi
run mutable_noalloc.fs 0 mutable_noalloc
if [[ -z "$selector" || "$selector" == mutable_noalloc ]]; then
    # --run measures heap growth, but only the AOT pipeline verifies NoAlloc.
    "$root/tools/build/b" slot -- "$rbtc" --arg 0 -o "$work/noalloc.rbo" \
        "$root/harness/rbt/mutable_noalloc.fs" || status=1
fi
run branch_continuations.fs 0 branch_continuations
run closure_control.fs 0 closure_control
run not_ready.fs 0 not_ready
run temp_name_collision.fs 0 temp_name_collision
run gc_lists.fs 0 gc_lists
run gc_global_array.fs 0 gc_global_array
run gc_large_arrays.fs 0 gc_large_arrays
run gc_roots.fs 0 gc_roots
run partial.fs 0 partial_app_mutable
run abbrev.fs 0 type_abbrev
run options.fs 0 option_members
run bytes.fs 0 byte_literal
run compound.fs 0 set_compound
run join.fs 0 join_regs
run parallel.fs 0 parallel_move
run shortcircuit.fs 0 shortcircuit_loop
run usecount.fs 0 usecount_overflow
run shadow.fs 0 local_shadow_loop
run names.fs 0 name_hygiene
run closure_pass.fs 0 closure_pass
run higher_order.fs 0 higher_order
run lists.fs 0 list_processing
run unions.fs 0 unions_patterns
run aggregates.fs 0 arrays_records_tuples
run interpreter.fs 0 stack_interpreter
run exceptions.fs 0 exception_handlers
run state.fs 0 mutable_state_algorithms
run nested_closure.fs 0 nested_closure
run if_while.fs 0 if_while_else
run du_mutable.fs 0 du_mutable
run du_alloc.fs 0 du_alloc
run printf_args.fs 0 printf_args
run measures.fs 0 units_of_measure
run generic_measure.fs 0 generic_measure units_of_measure
if (( ! matched )); then
    echo "regress: unknown case '$selector'" >&2
    exit 2
fi
exit "$status"
