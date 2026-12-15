#!/bin/bash
# Build the ACPICA oracle that produced harness/acpi/golden/*.txt.
# usage: build.sh ACPICA_SRC_DIR OUT_BINARY
#   ACPICA_SRC_DIR: an ACPICA source tree (github.com/acpica/acpica, master
#   0x20260930 was used). oracle.c is added as source/tools/acpiexec/oracle.c;
#   acpiexec's main (aemain.c) calls OracleMain when ORACLE is set, once
#   the table files are read into ListHead (both hooks applied below).
#   Run: ORACLE=1 OUT_BINARY dsdt.aml [ssdt.aml...] | grep '^@'
set -eu
A=$1; OUT=$2
cp "$(dirname "$0")/oracle.c" "$A/source/tools/acpiexec/oracle.c"
grep -q OracleMain "$A/source/tools/acpiexec/aemain.c" || \
    sed -i '/Build a local RSDT with all tables and let ACPICA/i\    if (getenv ("ORACLE")) { extern int OracleMain (ACPI_NEW_TABLE_DESC **); ExitCode = OracleMain (\&ListHead); goto ErrorExit; }' \
        "$A/source/tools/acpiexec/aemain.c"
grep -q 'oracle.o' "$A/generate/unix/acpiexec/Makefile" || \
    sed -i 's|^\(OBJECTS = \\\)$|\1\n\t$(OBJDIR)/oracle.o\\|' "$A/generate/unix/acpiexec/Makefile"
make -C "$A/generate/unix" acpiexec NOWERROR=TRUE -j8 >/dev/null
cp "$A/generate/unix/bin/acpiexec" "$OUT"
