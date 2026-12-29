#!/usr/bin/env bash
# In addition to tools/managed-rbo/run.sh (live heaps on Linux), exercise
# the freestanding linker with rbtc's own integer, array and memory lowering.
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p .cache
work=$(mktemp -d "$PWD/.cache/managed-link.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
export TMPDIR=$work RBTC=${RBTC:-$(tools/build/b path rbtc)}
compiler=("$RBTC")
if [[ $RBTC == *.dll ]]; then compiler=(dotnet "$RBTC"); fi
bash tools/managed-rbo/run.sh --emit "$work"

# Hex literals avoid thousands of source-level array initializers. The only
# executable input exercised here comes from the compiler above.
{
    cat <<'FS'
module ManagedProbe
open ManagedLink
let decode (s: string) =
    let digit i =
        let n = int s.[i]
        if n < 58 then n - 48 else n - 87
    Array.init (s.Length / 2) (fun i -> byte (digit (2*i) * 16 + digit (2*i+1)))
let read name =
    match name with
FS
    for input in "$work"/*.rbo; do
        printf '    | "%s" -> decode "' "${input##*/}"
        od -An -tx1 -v "$input" | tr -d ' \n'
        printf '"\n'
    done
    cat <<'FS'
    | _ -> failwith "unexpected RBO"
#if RBO_PROBE
let main (dst: int64) =
    let inputs = Array.map read (files ())
    match prepare inputs with
    | None -> -1L
    | Some plan ->
        let layout = plan.Layout
        let origin = 0x8000400000L
        if layout.Size > 131072 || not (link plan origin dst) then -2L
        else
            // Independent ELFs and the in-place loader must both use the
            // requested load base, not the address of the staging buffer.
            let mutable valid = true
            for i = 0 to layout.Initializers.Length - 1 do
                let slot = layout.Table + 8 * functions * i
                let target = kRd64 (kptrOf dst) (slot * 1<bytes>) - origin
                let range = layout.Ranges.[i]
                if target < int64 range.Text || target >= int64 (range.Text + range.Length) then valid <- false
            inputs.[2] <- inputs.[3]
            match prepare inputs with
            | None when valid -> 1L
            | _ -> -3L
#else
let main () =
    ManagedImage.exercise read
    1L
#endif
FS
} >"$work/probe.fs"
mapfile -t layers < <(awk 'NF && $1 !~ /^#/ {print $1} $1 == "os/proc.fs" {exit}' os/files.txt)
sources=(os/rbt_prelude.fs "${layers[@]}" os/managed_link.fs)
"${compiler[@]}" --run --define ADDR64 --define RBT --define RBO_PROBE --buffer 131072 --entry main \
    "${sources[@]}" "$work/probe.fs" 2>&1 | tee "$work/run.log"
grep -qx 'result 1' "$work/run.log"
"${compiler[@]}" --kernel --define ADDR64 --define RBT -o "$work/probe.rbo" --entry main \
    "${sources[@]}" os/cap_rpc.fs user/components/box.fs user/components/managed_image.fs "$work/probe.fs"
echo 'PASS: managed RBTAOTM1 native linking, range rejection and worker compile'
