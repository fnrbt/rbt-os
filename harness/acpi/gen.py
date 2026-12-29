#!/usr/bin/env python3
"""Build an F# Interactive script that runs the OS AML interpreter
(drivers/acpi/acpi_*.fs) over the given ACPI tables and prints the canonical dump.

usage: gen.py OUT.fsx TABLE.aml [TABLE.aml ...]   (DSDT first)
env: TRACE=all|dump, DIAG=1 (load errors), EVAL=\\PATH,\\PATH (extra values)
"""
import os
from pathlib import Path
import sys

here = Path(__file__).resolve().parent
osdir = here.parent.parent / 'drivers/acpi'
out, *tables = map(Path, sys.argv[1:])
offs = []
data = bytearray()
for table in tables:
    offs.append(len(data))
    data.extend(table.read_bytes())
    data.extend(b'\0' * (-len(data) % 8))
parts = ['let amlBytes = System.Convert.FromHexString("%s")\n' % data.hex(),
         'let amlOffs : int64[] = [| %s |]\n' % '; '.join('%dL' % o for o in offs)]


def strip(path):
    lines = path.read_text().split('\n')
    return '\n'.join(l for l in lines
                     if not l.startswith('[<AutoOpen>]') and not l.startswith('module ')) + '\n'


parts.append((here / 'plat_host.fs').read_text())
for f in ['acpi_obj.fs', 'acpi_field.fs', 'acpi_aml.fs', 'acpi_res.fs', 'acpi_init.fs', 'acpi_dump.fs']:
    parts.append('\n// ---- %s\n' % f + strip(osdir / f))
env = os.environ.get
main = ''
if env('TRACE') == 'all':
    main += 'aTrace <- 1\n'
if env('DIAG'):
    main += 'aDiag <- 1\n'
main += 'acpiBringUp ()\n'
if env('TRACE') == 'dump':
    main += 'aTrace <- 1\n'
main += 'dumpAll ()\n'
for e in (env('EVAL') or '').split(','):
    if e:
        main += 'evalPrint "%s"\n' % e.replace('\\', '\\\\')
parts.append(main)
out.write_text(''.join(parts))
