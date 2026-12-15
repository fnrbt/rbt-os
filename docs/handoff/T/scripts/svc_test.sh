#!/usr/bin/env bash
# private: OS EFI = list + acpi_client/service (P) + T drivers (fakehid/osdev) + hooks; multi os ec
set -uo pipefail
ROOT=$(pwd)
G=fakehid/runs/svc-ec-$$
mkdir -p "$G"
python3 -I - "$ROOT" "$G" <<'PY' || exit 1
import os, re, sys
root, g = sys.argv[1], sys.argv[2]
k = open(root + "/os/kernel.fs").read()
anchor = 'putS " (type help + Enter)\\n"\n'
assert anchor in k
k = k.replace(anchor, anchor + "\ntpdStart ()\necStart ()\n", 1)
if "\nacpiStart ()" not in k:
    m = "// --- PS/2 keyboard"
    assert m in k
    k = k.replace(m, "acpiStart ()\n\n" + m, 1)
open(os.path.join(root, g, "kernel.fs"), "w").write(k)
b = open(root + "/os/base.fs").read()
if "inputPtrPush" not in b:
    b += open(root + "/fakehid/osdev/base_input.fs.part").read()
open(os.path.join(root, g, "base.fs"), "w").write(b)
if os.path.exists(root + "/os/files.txt"):
    files = [l.split("#")[0].strip() for l in open(root + "/os/files.txt")]
    files = [f for f in files if f]
else:
    s = open(root + "/scripts/run_fake_gpu_vfio_user.sh").read()
    files = re.search(r"^OS_FILES=\((.*?)^\)", s, re.S | re.M).group(1).split()
svc = ["os/acpi_plat_os.fs","os/acpi_obj.fs","os/acpi_field.fs","os/acpi_aml.fs","os/acpi_res.fs","os/acpi_init.fs","os/acpi_dump.fs","os/acpi_svc.fs"]
d = "fakehid/osdev/"
mine = [d + "acpi_scan.fs", d + "lpss_i2c.fs", d + "pch_gpio.fs", d + "i2c_hid.fs", d + "ec.fs"]
drop = {"os/acpi_scan.fs", "os/lpss_i2c.fs", "os/pch_gpio.fs", "os/i2c_hid.fs", "os/ec.fs"}
out = []
for f in files:
    if f in drop: continue
    if f == "os/base.fs": out.append(g + "/base.fs")
    elif f == "os/kernel.fs":
        out += mine + [s for s in svc if s not in files] + [g + "/kernel.fs"]
    else:
        out.append(f)
        if f == "os/proc.fs" and "os/acpi_client.fs" not in files: out.append("os/acpi_client.fs")
open(os.path.join(root, g, "files"), "w").write("\n".join(out) + "\n")
PY
mapfile -t files <"$G/files"
EFI=$(tools/build/b path efi --files "${files[@]}" | tail -n 1)
[[ -r "$EFI" ]] || { echo "EFI build failed"; exit 1; }
rc=0
for m in ${MACHINES:-q35}; do
  W="$ROOT/$G/os-$m"
  OS_EFI="$EFI" WORKDIR="$W" harness/multi/multi.sh --mode os --machine $m ec >"$W.out" 2>&1 || rc=1
  grep -E '^os +ec|^MULTI' "$W.out"
done
echo "rc=$rc" > "$G/result.txt"; echo "$G"; exit $rc
