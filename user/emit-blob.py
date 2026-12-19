#!/usr/bin/env python3
"""Emit an F# module that wraps a binary file as a byte int[] literal."""
from pathlib import Path
import sys

if len(sys.argv) < 2:
    sys.exit("usage: emit-blob.py <binary> [<binary> ...]")

print("[<AutoOpen>]")
print("module UserBlobs")

for arg in sys.argv[1:]:
    path = Path(arg)
    data = path.read_bytes()
    name = f"{path.stem}Elf"
    print()
    print(f"// Embedded ELF: {path.name} ({len(data)} bytes)")
    print(f"let {name}Len = {len(data)}")
    print(f"let {name} : int[] = [|")
    per_line = 16
    for i in range(0, len(data), per_line):
        chunk = data[i:i + per_line]
        items = "; ".join(f"0x{b:02X}" for b in chunk)
        sep = ";" if i + per_line < len(data) else ""
        print(f"    {items}{sep}")
    print("|]")
