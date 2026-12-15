#!/usr/bin/env bash
# private: EFI = list + acpi_client/input after proc + T drivers + P service + hooks; ec + touchpad runs
set -uo pipefail
ROOT=$(pwd)
G=fakehid/runs/t2-$$
mkdir -p "$G"
python3 -I - "$ROOT" "$G" <<'PY' || exit 1
import os, re, sys
root, g = sys.argv[1], sys.argv[2]
k = open(root + "/os/kernel.fs").read()
anchor = 'putS " (type help + Enter)\\n"\n'
assert anchor in k
if "tpdStart ()" not in k:
    k = k.replace(anchor, anchor + "\ntpdStart ()\necStart ()\n", 1)
if "\nacpiStart ()" not in k:
    m = "// --- PS/2 keyboard"
    k = k.replace(m, "acpiStart ()\n\n" + m, 1)
open(os.path.join(root, g, "kernel.fs"), "w").write(k)
if os.path.exists(root + "/os/files.txt"):
    files = [l.split("#")[0].strip() for l in open(root + "/os/files.txt")]
    files = [f for f in files if f]
else:
    s = open(root + "/scripts/run_fake_gpu_vfio_user.sh").read()
    files = re.search(r"^OS_FILES=\((.*?)^\)", s, re.S | re.M).group(1).split()
svc = ["os/acpi_plat_os.fs","os/acpi_obj.fs","os/acpi_field.fs","os/acpi_aml.fs","os/acpi_res.fs","os/acpi_init.fs","os/acpi_dump.fs","os/acpi_svc.fs"]
mine = ["os/acpi_scan.fs", "os/lpss_i2c.fs", "os/pch_gpio.fs", "os/i2c_hid.fs", "os/ec.fs"]
out = []
for f in files:
    if f in mine: continue
    if f == "os/kernel.fs":
        out += mine + [s for s in svc if s not in files] + [g + "/kernel.fs"]
    else:
        out.append(f)
        if f == "os/proc.fs":
            for x in ("os/acpi_client.fs", "os/input.fs"):
                if x not in files: out.append(x)
open(os.path.join(root, g, "files"), "w").write("\n".join(out) + "\n")
PY
mapfile -t files <"$G/files"
EFI=$(tools/build/b path efi --files "${files[@]}" | tail -n 1)
[[ -r "$EFI" ]] || { echo "EFI build failed"; exit 1; }
rc=0
for spec in ${SPECS:-"q35:ec" "pc:ec" "q35:touchpad:gpio" "q35:touchpad:apic" "pc:touchpad:gpio"}; do
  m=${spec%%:*}; d=${spec#*:}
  W="$ROOT/$G/os-$m-${d//:/-}"
  OS_EFI="$EFI" WORKDIR="$W" harness/multi/multi.sh --mode os --machine $m $d >"$W.out" 2>&1 || rc=1
  grep -E '^os +|^MULTI' "$W.out" | sed "s/^/$m: /"
done
echo "rc=$rc" > "$G/result.txt"; echo "$G"; exit $rc
