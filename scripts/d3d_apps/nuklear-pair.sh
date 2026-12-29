#!/usr/bin/env bash
# Usage: bash scripts/d3d_apps/nuklear-pair.sh OUTDIR
# Compares Nuklear's Demo window between stock WineD3D (reference.sh) and RBT
# (nuklear.sh) twice: with raw vertices, and with NK_ZERO_VERTICES=1.
#
# OUTDIR must be absent or empty. The caller supplies the environment described
# in reference.sh and common.sh. For each ARM, raw and zero-vertices:
#   ARM/reference, ARM/target   each with inputs.txt and arm.txt from the helper
#   ARM/replay, ARM/compare     replayed target frames, and exact.py's output
#   ARM/commands.tsv            command names on both sides; no payloads
#   ARM/*.log                   output of each step
# OUTDIR/summary.tsv has one row per arm, with paths relative to OUTDIR.
#
# inputs.txt has one "NKINPUT NAME HEX" line per command, in order. arm.txt holds
# just the arm's name. Both arms always run. Exit status: 0 only if, in both arms,
# every step succeeded and the traces and images are identical; 2 for bad usage.

# No -e: a failure in one arm must not stop the other, so each is handled below.
set -uo pipefail
trap 'exit 130' INT
trap 'exit 143' TERM

die() { echo "nuklear-pair.sh: $*" >&2; exit 2; }

[[ $# == 1 && -n $1 ]] || die "usage: bash ${BASH_SOURCE[0]} OUTDIR"
[[ $1 != *[[:cntrl:]]* ]] || die "OUTDIR contains control characters"
[[ ! -L ${1%/} ]] || die "OUTDIR is a symbolic link: $1"
here=$(dirname -- "$(realpath -- "${BASH_SOURCE[0]}")") || die "cannot locate this script"
out=$(realpath -m -- "$1") || die "cannot resolve $1"
[[ $out != / ]] || die "refusing to use /"
mkdir -p -- "$out" || die "cannot create $out"
[[ -r $out && -w $out && -x $out ]] || die "no access to $out"
shopt -s nullglob dotglob
contents=("$out"/*)
shopt -u nullglob dotglob
((${#contents[@]} == 0)) || die "refusing to overwrite: $out is not empty"

# step LABEL LOG COMMAND...: on failure, show the log without any trace payloads.
step() {
    local label=$1 log=$2 status=0 line
    shift 2
    echo "$label: running"
    "$@" >"$log" 2>&1 </dev/null || status=$?
    ((status)) || return 0
    echo "$label: FAILED with status $status; log: $log" >&2
    while IFS= read -r line || [[ -n $line ]]; do
        [[ $line == *NKINPUT* ]] || printf '  %s\n' "$line" >&2
    done <"$log"
    return 1
}

# valid_trace FILE: nonempty, and every line is a complete NKINPUT record.
valid_trace() {
    local file=$1 lines
    [[ -f $file && -s $file ]] || return 1
    [[ $(tail -c 1 -- "$file" | wc -l) -eq 1 ]] || return 1
    lines=$(wc -l <"$file") || return 1
    [[ $(cut -s -d ' ' -f 1 -- "$file" | wc -l) -eq $lines ]] || return 1
    [[ $(cut -d ' ' -f 1 -- "$file" | sort -u) == NKINPUT ]] || return 1
    [[ $(cut -d ' ' -f 2 -- "$file" | tr -d 'A-Za-z0-9_\n' | wc -c) -eq 0 ]] || return 1
    [[ $(cut -d ' ' -f 2 -- "$file" | sort -u | head -n 1) != "" ]] || return 1
    [[ $(cut -d ' ' -f 3- -- "$file" | tr -d '0-9A-Fa-f \n' | wc -c) -eq 0 ]]
}

# command_name LINE: set name to its label, bounded in case the line is malformed.
command_name() {
    name=${1#* }
    name=${name%% *}
    name=${name:0:64}
}

# report_commands ARM REFERENCE TARGET REPORT: label every command, and echo the
# first divergence. Only cmp, in run_arm, decides whether the traces are identical.
report_commands() {
    local arm=$1 reference=$2 target=$3 report=$4
    local r t r_name t_name have_r have_t same name number=0 first=
    [[ -f $reference ]] || reference=/dev/null
    [[ -f $target ]] || target=/dev/null
    {
        printf 'command\treference\ttarget\tidentical\n'
        while :; do
            have_r=1 have_t=1
            IFS= read -r r <&3 || [[ -n $r ]] || have_r=0
            IFS= read -r t <&4 || [[ -n $t ]] || have_t=0
            ((have_r || have_t)) || break
            ((number += 1))
            r_name='(none)' t_name='(none)' same=no
            if ((have_r)); then command_name "$r"; r_name=$name; fi
            if ((have_t)); then command_name "$t"; t_name=$name; fi
            if ((have_r && have_t)) && [ "$r" = "$t" ]; then same=yes; fi
            if [[ $same == no && -z $first ]]; then
                first="command $number: reference $r_name, target $t_name"
            fi
            printf '%d\t%s\t%s\t%s\n' "$number" "$r_name" "$t_name" "$same"
        done
    } >"$report" 3<"$reference" 4<"$target" || return 1
    [[ -z $first ]] || echo "$arm: first divergent $first"
}

# run_arm ARM ZERO: run every step it can, and append a row to summary.tsv.
run_arm() {
    local arm=$1 dir=$out/$1 failed=0 side file digest
    local reference_ok=0 target_ok=0 replay_ok=0 traces_ok=1
    local identical=invalid image=not-run metrics=-
    local -A count=([reference]=- [target]=-) sha=([reference]=- [target]=-)
    export NK_AUDIT_INPUTS=1 NK_ZERO_VERTICES=$2

    echo "== $arm"
    if ! mkdir -- "$dir"; then
        printf '%s\t-\t-\t-\t-\tinvalid\tnot-run\t-\tfail\n' "$arm" >>"$out/summary.tsv"
        return 1
    fi

    step "$arm reference" "$dir/reference.log" \
        bash "$here/reference.sh" nuklear "$dir/reference" && reference_ok=1
    step "$arm target" "$dir/target.log" \
        env BUILD_ONLY=0 REFERENCE_DEMO=0 bash "$here/nuklear.sh" "$dir/target" && target_ok=1
    ((reference_ok && target_ok)) || failed=1

    for side in reference target; do
        file=$dir/$side/arm.txt
        if [[ ! -f $file ]]; then
            echo "$arm $side: missing $file" >&2
            failed=1
        elif [[ $(<"$file") != "$arm" ]]; then
            echo "$arm $side: $file does not say $arm" >&2
            failed=1
        fi

        file=$dir/$side/inputs.txt
        if [[ -f $file ]]; then
            count[$side]=$(wc -l <"$file")
            digest=$(sha256sum <"$file")
            sha[$side]=${digest%% *}
        fi
        if ! valid_trace "$file"; then
            echo "$arm $side: missing, empty or malformed $file" >&2
            traces_ok=0
        fi
    done

    if ((traces_ok)); then
        if cmp -s -- "$dir/reference/inputs.txt" "$dir/target/inputs.txt"; then
            identical=yes
        else
            identical=no
        fi
    fi
    [[ $identical == yes ]] || failed=1
    echo "$arm: input traces identical: $identical" \
        "(reference ${count[reference]} commands, target ${count[target]})"
    if ! report_commands "$arm" "$dir/reference/inputs.txt" "$dir/target/inputs.txt" \
        "$dir/commands.tsv"; then
        echo "$arm: cannot write $dir/commands.tsv" >&2
        failed=1
    fi

    if ((target_ok)) && mkdir -- "$dir/replay" &&
        step "$arm replay" "$dir/replay.log" \
            env EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 \
            dotnet fsi --exec "$here/../d3d_diff/Replay.fsx" \
            "$dir/target/capture/frames" "$dir/replay"; then
        if [[ -s $dir/replay/index.tsv ]]; then
            replay_ok=1
        else
            echo "$arm replay: no index.tsv in $dir/replay; log: $dir/replay.log" >&2
        fi
    fi

    if ((reference_ok && replay_ok)); then
        if python3 "$here/exact.py" "$dir/reference" "$dir/replay" "$dir/compare"; then
            image=exact
        else
            image=fail
        fi
        [[ ! -f $dir/compare/metrics.json ]] || metrics=$arm/compare/metrics.json
    else
        echo "$arm: images not compared, because an earlier step failed" >&2
    fi
    [[ $image == exact && $metrics != - ]] || failed=1

    local result=pass
    ((!failed)) || result=fail
    printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$arm" \
        "${count[reference]}" "${count[target]}" "${sha[reference]}" "${sha[target]}" \
        "$identical" "$image" "$metrics" "$result" >>"$out/summary.tsv" || failed=1
    echo "$arm: $result"
    return "$failed"
}

printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' arm command_count target_command_count \
    reference_inputs_sha256 target_inputs_sha256 inputs_identical image_result \
    metrics result >"$out/summary.tsv" || die "cannot write $out/summary.tsv"

status=0
run_arm raw 0 || status=1
run_arm zero-vertices 1 || status=1

echo "== summary: $out/summary.tsv"
cat -- "$out/summary.tsv" || status=1
exit "$status"
