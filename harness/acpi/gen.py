#!/usr/bin/env python3
"""Build a host-mode (fsc JIT) program that runs the OS AML interpreter
(os/acpi_*.fs) over the given ACPI tables and prints the canonical dump.

usage: gen.py OUT.fsx TABLE.aml [TABLE.aml ...]   (DSDT first)
env: TRACE=all|dump, DIAG=1 (load errors), EVAL=\\PATH,\\PATH (extra values)
"""
import os
import sys

here = os.path.dirname(os.path.abspath(__file__))
osdir = os.path.join(here, '..', '..', 'os')
out = sys.argv[1]
blobs = [open(f, 'rb').read() for f in sys.argv[2:]]
offs = []
data = b''
for b in blobs:
    offs.append(len(data))
    data += b
    while len(data) % 8:
        data += b'\0'
parts = ['let amlHex = "%s"\n' % data.hex().upper(),
         'let amlOffs : int64[] = [| %s |]\n' % '; '.join('%dL' % o for o in offs)]


def strip(path):
    lines = open(path).read().split('\n')
    return '\n'.join(l for l in lines
                     if not l.startswith('[<AutoOpen>]') and not l.startswith('module ')) + '\n'


parts.append(strip(os.path.join(here, 'plat_host.fs')))
for f in ['acpi_obj.fs', 'acpi_field.fs', 'acpi_aml.fs', 'acpi_res.fs', 'acpi_init.fs', 'acpi_dump.fs']:
    parts.append('// ---- %s\n' % f + strip(os.path.join(osdir, f)))
env = os.environ.get
main = 'initChars ()\ndecodeTables ()\nhsInit 4096\n'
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
open(out, 'w').write(''.join(parts))
