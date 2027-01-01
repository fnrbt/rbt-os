#!/usr/bin/env python3
"""Pack Pure-F# `rbt_nt.dll` + code-free PE facades + real unmodified Win64 EXE
into an RBT-OS `RPK1` runtime asset bundle (ZERO ntoskrnl.exe, ZERO win32k.sys!).
"""
from pathlib import Path
import struct
import sys


def main():
    if len(sys.argv) < 4:
        sys.exit("usage: pack_rpk1.py OUT.rpk1 RBT_NT_OUT TARGET_EXE [EXTRA_DLL ...]")
    out_rpk = Path(sys.argv[1])
    nt_out = Path(sys.argv[2])
    target_exe = Path(sys.argv[3])
    extras = [Path(p) for p in sys.argv[4:]]

    assets = []
    # 1. Manifest naming target executable
    assets.append(("app.manifest", (target_exe.name + "\n").encode("ascii")))
    # 2. Canonical 100% pure-F# rbt_nt.dll
    assets.append(("rbt_nt.dll", (nt_out / "rbt_nt.dll").read_bytes()))
    # 3. All code-free RO PE facades (zero ReactOS kernel DLLs!)
    for p in sorted(nt_out.glob("*.dll")) + sorted(nt_out.glob("*.drv")):
        if p.name == "rbt_nt.dll":
            continue
        low = p.name.lower()
        assert low not in ("ntoskrnl.exe", "win32k.sys", "ros_kernel32.dll"), f"FORBIDDEN: {p.name}"
        assets.append((low, p.read_bytes()))
    # 4. Any optional retained pure user-space compat DLLs
    for p in extras:
        low = p.name.lower()
        assert low not in ("ntoskrnl.exe", "win32k.sys", "ntdll.dll", "kernel32.dll", "user32.dll", "gdi32.dll")
        assets.append((low, p.read_bytes()))
    # 5. Unmodified real x64 Windows target executable
    assets.append((target_exe.name, target_exe.read_bytes()))

    # Deduplicate by lowercase name (last wins if explicit override)
    dedup = {}
    order = []
    for name, data in assets:
        key = name.lower()
        if key not in dedup:
            order.append(key)
        dedup[key] = (name, data)

    buf = bytearray(b"RPK1")
    buf.extend(struct.pack("<I", len(order)))
    for key in order:
        name, data = dedup[key]
        nb = name.encode("ascii")
        buf.extend(struct.pack("<I", len(nb)))
        buf.extend(nb)
        buf.extend(struct.pack("<I", len(data)))
        buf.extend(data)

    out_rpk.parent.mkdir(parents=True, exist_ok=True)
    out_rpk.write_bytes(bytes(buf))
    print(f"Packed {out_rpk} ({len(buf):,} bytes, {len(order)} assets, target={target_exe.name}, ntoskrnl=0, win32k=0)")


if __name__ == "__main__":
    main()
