#!/bin/bash
# Hardware-abstraction ratchet for os/ (track RC; docs/handoff/RBT/OS_TRACKS.txt "HARDWARE ABSTRACTION").
# Driver code must not handle raw addresses, widths, the TSC or compiler object layout. This counts the
# raw primitives per file in os/files.txt (ptrRead*/ptrWrite*, objAddr, cpuRdtsc, structAt on a raw int)
# outside the allowlist and compares each count with docs/handoff/RC/hw_baseline.tsv.
#   - a count may only go down (a file above its baseline fails);
#   - a file not in the baseline (new file) must be 0;
#   - --report prints the same but always exits 0 (the gate item runs report-only until main switches it);
#   - --update rewrites the baseline from the current tree (RC only, in an RC set).
# Allowlisted files are where hardware and layout knowledge belongs: addr.fs, addr_k.fs, page.fs and the
# runtime glue; they are reported but never fail.
set -u
HERE=$(cd "$(dirname "$0")" && pwd)
cd "${HW_ROOT:-$(dirname "$0")/..}"
BASE=${HW_BASELINE:-docs/handoff/RC/hw_baseline.tsv}
# Layer files (OS layer v1, docs/handoff/RC/layer/v1/README.txt) plus the page allocator.
ALLOW='^os/(rc_attrs|units|raw|addr|addr_k|time|mem|hw|rt_str|rt_boot|rt|rt_heap|stubs|dma|dev|pci_compat|page)\.fs$'
PAT='\b(ptrRead(8|16|32|64)|ptrWrite(8|16|32|64)|objAddr|cpuRdtsc|structAt)\b'
count() { grep -v '^\s*//' "$1" | grep -oE "$PAT" | wc -l; }
mapfile -t F < <(grep -v '^\s*#' os/files.txt | grep -v '^\s*$' | grep '^os/')
if [ "${1:-}" = "--update" ]; then
  { echo -e "# file\traw_uses (ratchet: may only go down; RC owns updates)"; for f in "${F[@]}"; do [[ $f =~ $ALLOW ]] && continue; echo -e "$f\t$(count $f)"; done; } > $BASE
  echo "baseline written: $BASE"; exit 0
fi
fail=0; total=0; down=0
# Deadline opacity (README "OPAQUE VALUE TYPES"): outside time.fs a Deadline is only passed to/returned from time.fs.
NL=(); for f in "${F[@]}"; do [ "$f" = os/time.fs ] || NL+=("$f"); done
if ! python3 "$HERE/check_deadline_opaque.py" "${NL[@]}"; then fail=1; fi
# KPtr offsets are int<bytes> (RC.22): a plain-int offset/length into k* outside the layer is reported here
# with the fix (FCS also rejects it at compile time; this names the call and the rewrite).
NLK=(); for f in "${F[@]}"; do [[ $f =~ $ALLOW ]] || NLK+=("$f"); done
if [ ${#NLK[@]} -gt 0 ]; then
  kout=$(python3 "$HERE/retype_offsets.py" --lint "${NLK[@]}")
  if [ -n "$kout" ]; then echo "$kout" | sed 's/^/FAIL /'; echo "  fix: python3 scripts/retype_offsets.py FILE (then review the REVIEW lines)"; fail=1; fi
fi
# Structural rule: module Raw (os/raw.fs) is reachable from layer files only.
for f in "${F[@]}"; do
  [[ $f =~ $ALLOW ]] && continue
  if grep -v '^\s*//' "$f" | grep -qE '(^|[^A-Za-z0-9_])(open Raw\b|Raw\.)'; then echo "FAIL $f: uses module Raw outside the layer"; fail=1; fi
  # Layer-internal definitions are named lyr* (fsc has no tested 'private'); only layer files may use them.
  if grep -v '^\s*//' "$f" | grep -qE '(^|[^A-Za-z0-9_])lyr[A-Z]'; then echo "FAIL $f: uses a layer-internal lyr* name outside the layer"; fail=1; fi
  # Compiler knowledge stays in the layer: outside it, #if/#elif may test ADDR64 only (never RBT, FSC_INT32, ...).
  bad=$(grep -nE '^\s*#(if|elif)\b' "$f" | sed -E 's/#(if|elif)//' | grep -E '[A-Za-z_][A-Za-z0-9_]*' | grep -vE '^[0-9]+:[[:space:]!()&|]*ADDR64[[:space:]()]*$' | head -3)
  if [ -n "$bad" ]; then echo "FAIL $f: compiler-identifying #if outside the layer (only ADDR64 allowed): $(echo $bad)"; fail=1; fi
done
for f in "${F[@]}"; do
  n=$(count "$f"); [[ $f =~ $ALLOW ]] && continue
  total=$((total + n))
  b=$(awk -F'\t' -v f="$f" '$1==f {print $2}' $BASE)
  if [ -z "$b" ]; then
    [ "$n" -eq 0 ] || { echo "FAIL $f: new file with $n raw uses (must be 0; use addr.fs/addr_k.fs helpers)"; fail=1; }
  elif [ "$n" -gt "$b" ]; then
    echo "FAIL $f: $n raw uses > baseline $b (ratchet)"; fail=1
  elif [ "$n" -lt "$b" ]; then
    echo "down $f: $n < baseline $b"; down=1
  fi
done
echo "raw uses outside the allowlist: $total"
# Temporary fsc-only runtime hooks in os/rt.fs (RB7 option B, approved 2026-12-16): every hook line is tagged
# `// RC-HOOK: moves in <set> (owner)`. Their count may only go down (ratchet in docs/handoff/RC/hook_baseline.txt,
# a single number; 0 when absent) and must reach 0 by S5. Hooks never cross a process boundary and are absent from
# the rbt build (they sit inside #else of #if RBT).
hookfail=0; hooks=0; [ ${#F[@]} -gt 0 ] && hooks=$(cat "${F[@]}" </dev/null 2>/dev/null | grep -c "RC-HOOK:" || true)
hb=$(grep -oE '^[0-9]+' docs/handoff/RC/hook_baseline.txt 2>/dev/null | head -1); hb=${hb:-0}
echo "RC-HOOK lines: $hooks (baseline $hb)"
[ "$hooks" -le "$hb" ] || { echo "FAIL: RC-HOOK lines $hooks > baseline $hb (hooks may only go down; enforced even with --report)"; hookfail=1; }
# Temporary files (rt_heap.fs: runtime moved out of ipc.fs by M8; pci_compat.fs: MSI-X compat): line ratchet in
# docs/handoff/RC/temp_baseline.txt, enforced even with --report; each must be gone by S5.
while IFS=$'\t' read -r tf tmax _; do
  case "$tf" in ''|\#*) continue;; esac
  [ -f "$tf" ] || continue
  tn=$(grep -vE '^\s*(//|$)' "$tf" | wc -l)
  echo "temporary $tf: $tn lines (max $tmax)"
  [ "$tn" -le "$tmax" ] || { echo "FAIL: temporary $tf grew to $tn lines > $tmax (may only shrink; RC owns the baseline)"; hookfail=1; }
done < <(cat docs/handoff/RC/temp_baseline.txt 2>/dev/null)
# Host-build parity (RB6, main 12-16): every public name in os/raw.fs needs a host version in
# tools/hostbuild/layer/Raw.fs, added in the same set, or the host build stops compiling the layer.
# Enforced even with --report.
if [ -f tools/hostbuild/check_raw_parity.sh ]; then
  bash tools/hostbuild/check_raw_parity.sh os/raw.fs tools/hostbuild/layer/Raw.fs || hookfail=1
fi
[ "${hookfail:-0}" -eq 0 ] || exit 1
if [ $fail -eq 0 ]; then echo "PASS: no file above its baseline"; elif [ "${1:-}" = "--report" ]; then echo "REPORT: files above baseline (not enforced yet)"; else exit 1; fi
