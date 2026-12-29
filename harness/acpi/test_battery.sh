#!/usr/bin/env bash
# Run the production interpreter and supply driver against the EC corpus and
# the same SSDT as battery_linux.sh. Optional argument: a fresh Linux log.
# Set OS_SERIAL to additionally compare a native QEMU boot of that SSDT;
# capture at least five _TZP samples (one second after ACPI service ready).
set -euo pipefail
h=$(cd "$(dirname "$0")" && pwd)
w=$(mktemp -d)
trap 'rm -rf "$w"' EXIT
"${IASL:-iasl}" -p "$w/battery" "$h/battery.asl"
python3 -I "$h/gen.py" "$w/Aml.fsx" "$h/corpus/q35.dsdt" "$h/corpus/ec.aml" "$w/battery.aml"
# gen.py concatenates the AML modules; expose them under Aml for FSI, with
# the interpreter's own decimal writer in place of the kernel console's.
sed -i '/^dumpAll ()$/d' "$w/Aml.fsx"
printf '\nlet putdU = outDec\n' >> "$w/Aml.fsx"
cp "$h"/../../services/power/{acpi_thermal,backlight,acpi_power}.fs "$w/"
sed '/^module AcpiPanel$/a open Aml' "$h/../../services/power/acpi_panel.fs" > "$w/AcpiPanel.fs"
sed '/^module Battery$/a open Aml' "$h/../../services/power/battery.fs" > "$w/Battery.fs"
cp "$h/battery_test.fsx" "$w/"
dotnet fsi --exec "$w/battery_test.fsx" "${1:-$h/golden/battery.txt}"
