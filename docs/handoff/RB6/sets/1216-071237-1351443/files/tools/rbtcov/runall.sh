#!/bin/bash
# tools/rbtcov/runall.sh RBT FSC OUTROOT [--prelude F] [--define SYM]...
# The W7 coverage run: FSC/os/files.txt (cumulative, compile order) plus the ACPI and storage chains
# that are not in files.txt. Writes OUTROOT/{main,acpi,storage}/coverage.tsv, fcs-errors.tsv, and
# OUTROOT/SUMMARY.txt. RBT: an rbt-compiler tree or "pin" (see run.sh). Heavy (about 9 min, 1.4 GB):
# run it through tools/build/b slot --remote-ok.
H=$(cd "$(dirname "$0")" && pwd); RBT=$1; FSC=$(cd "$2" && pwd); OUT=$3
mkdir -p "$OUT"; OUT=$(cd "$OUT" && pwd)
shift 3; EXTRA=("$@")
"$H/run.sh" "$RBT" "$FSC" "$OUT/main" "${EXTRA[@]}" > "$OUT/main.log" 2>&1
DLL=$(cat "${RBTCOV_CACHE:-$FSC/.cache/rbtcov}/harness.path" 2>/dev/null)
[ -f "$DLL" ] || { echo "rbtcov: harness build failed, see $OUT/main.log"; tail -20 "$OUT/main.log"; exit 1; }
# the files outside files.txt, each chain after the tree's own files.txt (minus kernel.fs)
MAIN=$(grep -v '^#' "$FSC/os/files.txt" | grep -v '^$')
{ echo "$MAIN" | grep -v kernel.fs; printf "%s\n" os/acpi_plat_os.fs os/acpi_obj.fs os/acpi_field.fs os/acpi_aml.fs os/acpi_res.fs os/acpi_init.fs os/acpi_dump.fs os/acpi_svc.fs os/kernel.fs; } > "$OUT/extras-acpi.txt"
{ echo "$MAIN" | grep -v kernel.fs; printf "%s\n" os/bdev.fs os/nvme.fs os/ahci.fs os/storage.fs os/mbench.fs; } > "$OUT/extras-storage.txt"
for x in acpi storage; do
  mkdir -p "$OUT/$x"
  only=$(grep -vxF -f <(echo "$MAIN") "$OUT/extras-$x.txt" | while read -r f; do [ -f "$FSC/$f" ] && echo "$f"; done | sed 's/[.]/[.]/g; s/^/^/; s/$/$/' | paste -sd'|')
  [ -n "$only" ] || continue
  JS_FSHARP_TYPED_COLLECT_GAPS=1 /usr/bin/time -f "RUN RSS %M KB %e s" timeout 3600 dotnet "$DLL" "$FSC" "$OUT/$x" "${EXTRA[@]}" --list "$OUT/extras-$x.txt" --only "$only" 2>&1 | grep -vE "^\[(compile|gc|jit|lower|cps-precfg)" > "$OUT/$x.log"
done
python3 -I "$H/summarize.py" "$OUT" > "$OUT/SUMMARY.txt"
cat "$OUT/SUMMARY.txt"
