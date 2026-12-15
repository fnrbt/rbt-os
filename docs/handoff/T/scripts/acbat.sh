#!/usr/bin/env bash
# private: OS list + P's service files + acpiStart; multi --mode both acpi ec
set -u
ROOT=$(pwd); W=$ROOT/fakehid/runs/acbat-$$; mkdir -p $W
mapfile -t base < <(bash scripts/os_files.sh)
svc=(os/acpi_plat_os.fs os/acpi_obj.fs os/acpi_field.fs os/acpi_aml.fs os/acpi_res.fs os/acpi_init.fs os/acpi_dump.fs os/acpi_svc.fs)
has() { local x; for x in "${base[@]}"; do [ "$x" = "$1" ] && return 0; done; return 1; }
files=()
for f in "${base[@]}"; do
  if [ "$f" = os/kernel.fs ]; then
    for s in "${svc[@]}"; do has "$s" || files+=("$s"); done
    if grep -q '^acpiStart ()' os/kernel.fs; then files+=(os/kernel.fs)
    else awk '/^\/\/ --- PS\/2 keyboard/ && !d { print "acpiStart ()\n"; d = 1 } { print }' os/kernel.fs > $W/kernel.fs; files+=(${W#$ROOT/}/kernel.fs); fi
  else files+=("$f"); fi
done
EFI=$(tools/build/b path efi --files "${files[@]}" | tail -1)
[ -r "$EFI" ] || { echo "EFI build failed"; exit 1; }
rc=0
for m in ${MACHINES:-q35 pc}; do
  OS_EFI="$EFI" WORKDIR="$W/multi-$m" harness/multi/multi.sh --mode both --machine $m acpi ec > $W/multi-$m.log 2>&1 || rc=1
  grep -E '^(linux|os) +|^MULTI' $W/multi-$m.log | sed "s/^/$m: /"
done
echo "$W rc=$rc"; exit $rc
