#!/bin/bash
# Hardware-abstraction ratchet for os/ (track RC; docs/handoff/RBT/OS_TRACKS.txt "HARDWARE ABSTRACTION").
# Driver code must not handle raw addresses, widths, the TSC or compiler object layout. This counts the
# raw primitives per file in os/files.txt (ptrRead*/ptrWrite*, objAddr, cpuRdtsc, structAt on a raw int)
# outside the allowlist. No driver exceptions, including in historical --report claims.
# Allowlisted files are where hardware and layout knowledge belongs: addr.fs, addr_k.fs, page.fs and the
# runtime glue; they are reported but never fail.
set -u
HERE=$(cd "$(dirname "$0")" && pwd)
cd "${HW_ROOT:-$(dirname "$0")/..}"
# Layer files (OS layer v1, docs/handoff/RC/layer/v1/README.txt) plus the page allocator.
ALLOW='^os/(rc_attrs|units|raw|addr|addr_k|time|mem|hw|rt_str|rt_boot|rt|rt_heap|stubs|dma|dev|pci_compat|page|arch/(x64|arm64)/[a-z0-9_]+)\.fs$'
PAT='\b(ptrRead(8|16|32|64)|ptrWrite(8|16|32|64)|objAddr|cpuRdtsc|structAt)\b'
count() { grep -v '^\s*//' "$1" | grep -oE "$PAT" | wc -l; }
sources=$(bash scripts/os_files.sh --sources) || exit 1
mapfile -t F < <(awk '/^(os|lib|drivers|services|user)\// {print $1}' <<< "$sources")
fail=0; total=0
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
  # Layer-internal definitions are named lyr*; only layer files may use them.
  if grep -v '^\s*//' "$f" | grep -qE '(^|[^A-Za-z0-9_])lyr[A-Z]'; then echo "FAIL $f: uses a layer-internal lyr* name outside the layer"; fail=1; fi
  # Only the kernel entry can select a standalone boot graph.
  profile=ADDR64
  if [[ $f == os/kernel.fs ]]; then
    profile='(ADDR64|NETWORK_PROBE|TCP_PROBE|FIRMWARE_PROBE|NETWORK_PROBE (&&|\|\|) FIRMWARE_PROBE|TCP_PROBE && !FIRMWARE_PROBE)'
  fi
  bad=$(grep -nE '^\s*#(if|elif)\b' "$f" | sed -E 's/#(if|elif)//' | grep -E '[A-Za-z_][A-Za-z0-9_]*' | grep -vE "^[0-9]+:[[:space:]!()&|]*$profile[[:space:]()]*$" | head -3)
  if [ -n "$bad" ]; then echo "FAIL $f: compiler-identifying #if outside the layer: $(echo $bad)"; fail=1; fi
done
for f in "${F[@]}"; do
  [[ $f =~ $ALLOW ]] && continue
  [[ -r $f ]] || { echo "FAIL: missing $f"; fail=1; continue; }
  n=$(count "$f")
  total=$((total + n))
  if (( n != 0 )); then
    echo "FAIL $f: $n raw uses outside the hardware layer"
    fail=1
  fi
done
echo "raw uses outside the allowlist: $total"
# No compiler hooks remain. The only transition markers still in the tree
# are the eight PCI tuple-to-Bdf wrappers, tracked separately from the ABI.
hookfail=0
if grep -nHF 'RC-HOOK:' "${F[@]}" | grep -vE '^os/pci\.fs:[0-9]+:// RC-HOOK: compat \(bus,dev,fn\) API,'; then
  echo "FAIL: legacy runtime hooks"; hookfail=1
fi
pci_hooks=$(grep -cF 'RC-HOOK:' os/pci.fs)
if [ "$pci_hooks" -gt 8 ]; then echo "FAIL: PCI compatibility hooks grew to $pci_hooks"; hookfail=1; fi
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
(( fail == 0 )) || exit 1
echo "PASS: no raw driver access"
