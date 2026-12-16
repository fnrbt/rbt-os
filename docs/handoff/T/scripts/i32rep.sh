#!/usr/bin/env bash
# private (track T): fsc --int32-report over a materialized tree ($1), report to $2
set -u
cd "$1"
mapfile -t base < <(bash scripts/os_files.sh)
svc=(os/acpi_plat_os.fs os/acpi_obj.fs os/acpi_field.fs os/acpi_aml.fs os/acpi_res.fs os/acpi_init.fs os/acpi_dump.fs os/acpi_svc.fs)
has() { local x; for x in "${base[@]}"; do [ "$x" = "$1" ] && return 0; done; return 1; }
files=()
for f in "${base[@]}"; do
  if [ "$f" = os/kernel.fs ]; then
    for s in "${svc[@]}"; do has "$s" || files+=("$s"); done
    files+=(os/kernel.fs)
  else files+=("$f"); fi
done
FSC_INT32_REPORT_FILES="os/i2c_hid.fs,os/elan_i2c.fs,os/lpss_i2c.fs,os/pch_gpio.fs,os/acpi_scan.fs,os/amd_fch.fs,os/input.fs,os/ec.fs,os/acpi_buttons.fs,os/touchpad.fs" \
  timeout 3000 dotnet /home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackK/buildP/fsc.dll --int32-report "$2" --int32-report-files os/i2c_hid.fs,os/elan_i2c.fs,os/lpss_i2c.fs,os/pch_gpio.fs,os/acpi_scan.fs,os/amd_fch.fs,os/input.fs,os/ec.fs,os/acpi_buttons.fs,os/touchpad.fs --emit-pe "$3" "${files[@]}"
