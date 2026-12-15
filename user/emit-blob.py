#!/usr/bin/env python3
"""Emit an F# module that wraps a binary file as a byte int[] literal."""
import sys, os

if len(sys.argv) != 2:
    print("usage: emit-blob.py <binary>", file=sys.stderr)
    sys.exit(1)

path = sys.argv[1]
with open(path, "rb") as f:
    data = f.read()

name = os.path.splitext(os.path.basename(path))[0]
print("[<AutoOpen>]")
print("module UserBlobs")
print()
print(f"// Embedded ELF: {path} ({len(data)} bytes)")
print(f"let helloElfLen = {len(data)}")
print()
print("let helloElf : int[] = [|")
per_line = 16
for i in range(0, len(data), per_line):
    chunk = data[i:i + per_line]
    items = "; ".join(f"0x{b:02X}" for b in chunk)
    sep = ";" if i + per_line < len(data) else ""
    print(f"    {items}{sep}")
print("|]")
