#!/usr/bin/env python3
"""Inspect a dispatch-dump directory produced by fake_gpu_vfio_user.py.

Each dispatch_NNNN consists of:
  - dispatch_NNNN.json     metadata (grid, threadgroup, rsrc, user_data, ...)
  - dispatch_NNNN.bin      raw shader bytes (amdgcn-gfx803 ISA)
  - dispatch_NNNN.kernarg.bin   optional: bytes at user_data[0:1] VA

This tool reads them, prints a human-readable summary, and does a *very
shallow* decode of the first few SOPP/SOP1/SOP2/SMEM instructions to
sanity-check that the shader bytes look like real GCN3 (vs. zeros or
garbage). It is not a full disassembler — that lives in ../gpu/AmdGcn3.fs.

Run:
    python3 tools/inspect_dispatch.py /tmp/fsc-amd-dispatch-dump
"""

import argparse
import glob
import json
import os
import struct
import sys


def decode_sopp_quick(instr: int) -> str | None:
    """Decode a handful of SOPP instructions just so the inspector can show
    something useful for the typical compute-kernel epilogue. Anything not
    recognized returns None."""
    op_field = (instr >> 16) & 0x7F
    simm = instr & 0xFFFF
    if (instr & 0xFF800000) != 0xBF800000:
        return None
    table = {
        0x00: "s_nop",
        0x01: "s_endpgm",
        0x02: "s_branch",
        0x04: "s_cbranch_scc0",
        0x05: "s_cbranch_scc1",
        0x08: "s_cbranch_execz",
        0x09: "s_cbranch_execnz",
        0x0a: "s_barrier",
        0x0c: "s_waitcnt",
    }
    name = table.get(op_field)
    if name is None:
        return None
    if name in ("s_endpgm", "s_barrier"):
        return name
    if name == "s_waitcnt":
        # 16-bit simm packs vmcnt(3:0,15:14), expcnt(6:4), lgkmcnt(11:8)
        vmcnt = ((simm >> 0) & 0xF) | (((simm >> 14) & 0x3) << 4)
        expcnt = (simm >> 4) & 0x7
        lgkmcnt = (simm >> 8) & 0xF
        parts = []
        if vmcnt != 0xF:
            parts.append(f"vmcnt({vmcnt})")
        if expcnt != 0x7:
            parts.append(f"expcnt({expcnt})")
        if lgkmcnt != 0xF:
            parts.append(f"lgkmcnt({lgkmcnt})")
        return "s_waitcnt " + " ".join(parts) if parts else "s_waitcnt"
    if name == "s_nop":
        return f"s_nop {simm}"
    return f"{name} (simm=0x{simm:04x})"


def decode_smem_quick(instr: int) -> str | None:
    """SMEM (s_load_*) format on gfx803: 0xC0xxxxxx upper byte range."""
    if (instr & 0xFC000000) != 0xC0000000:
        return None
    op = (instr >> 18) & 0xFF  # not the exact field but close enough for ID
    sdata = (instr >> 6) & 0x7F
    sbase = (instr >> 0) & 0x3F
    op_table = {
        0x00: "s_load_dword",
        0x01: "s_load_dwordx2",
        0x02: "s_load_dwordx4",
        0x03: "s_load_dwordx8",
        0x04: "s_load_dwordx16",
    }
    # The actual op encoding takes bits [22:18] on gfx803. Re-extract.
    op = (instr >> 18) & 0x1F
    name = op_table.get(op, f"s_load_op{op}")
    return f"{name} sdata=s{sdata}, sbase=s{sbase}"


def shallow_decode(b: bytes, max_instrs: int = 8) -> list[str]:
    """Walk the first few 32-bit instructions and decode opportunistically."""
    out = []
    for i in range(0, min(len(b), max_instrs * 4), 4):
        if i + 4 > len(b):
            break
        instr = struct.unpack_from("<I", b, i)[0]
        if instr == 0:
            out.append(f"  +0x{i:04x}: 0x{instr:08x}     ; zero — padding")
            break
        decoded = decode_sopp_quick(instr) or decode_smem_quick(instr)
        decoded_text = f"  ; {decoded}" if decoded else ""
        out.append(f"  +0x{i:04x}: 0x{instr:08x}{decoded_text}")
        if decoded == "s_endpgm":
            break
    return out


def fmt_user_data(user_data: list[int]) -> str:
    """Compact rendering of the 16 USER_DATA SGPRs, only showing nonzero
    entries (real kernels often only use [0:3])."""
    nonzero = [(i, v) for i, v in enumerate(user_data) if v]
    if not nonzero:
        return "all zero"
    return ", ".join(f"[{i}]=0x{v:x}" for i, v in nonzero)


def inspect_one(dispatch_id: str, json_path: str) -> None:
    with open(json_path) as fh:
        meta = json.load(fh)
    base = os.path.dirname(json_path)
    shader_path = os.path.join(base, dispatch_id + ".bin")
    kernarg_path = os.path.join(base, dispatch_id + ".kernarg.bin")
    print(f"=== {dispatch_id} ===")
    print(f"  ring                : {meta['ring']} (vmid={meta['vmid']})")
    print(f"  isa                 : {meta['isa']}")
    print(f"  shader_va           : 0x{meta['shader_va']:x}  size={meta['shader_size']}")
    print(f"  grid                : {meta['grid_x']} x {meta['grid_y']} x {meta['grid_z']}")
    print(f"  threadgroup         : {meta['threadgroup_x']} x {meta['threadgroup_y']} x {meta['threadgroup_z']}")
    print(f"  compute_pgm_rsrc1   : 0x{meta['compute_pgm_rsrc1']:08x}")
    print(f"  compute_pgm_rsrc2   : 0x{meta['compute_pgm_rsrc2']:08x}")
    print(f"  user_data           : {fmt_user_data(meta['user_data'])}")
    if meta.get("kernarg_va"):
        print(f"  kernarg_va          : 0x{meta['kernarg_va']:x}  size={meta['kernarg_size']}")
    # Shader bytes preview + shallow decode
    if os.path.exists(shader_path):
        with open(shader_path, "rb") as fh:
            shader = fh.read()
        print(f"  shader bytes (first {min(len(shader), 32)} as hex):")
        print(f"    {shader[:32].hex(' ')}")
        print(f"  shallow decode (first 8 instrs):")
        for line in shallow_decode(shader, max_instrs=8):
            print(line)
    # Kernarg buffer first 32 bytes
    if os.path.exists(kernarg_path):
        with open(kernarg_path, "rb") as fh:
            karg = fh.read()
        print(f"  kernarg bytes (first {min(len(karg), 32)} as hex):")
        print(f"    {karg[:32].hex(' ')}")
        # If the first two dwords look like 32-bit values, print them.
        if len(karg) >= 8:
            v0, v1 = struct.unpack_from("<II", karg, 0)
            print(f"    interpreted as dwords: [0]=0x{v0:08x} [1]=0x{v1:08x}")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument(
        "dump_dir",
        help="Directory containing dispatch_NNNN.{json,bin,kernarg.bin} files.",
    )
    args = ap.parse_args()
    pattern = os.path.join(args.dump_dir, "dispatch_*.json")
    paths = sorted(glob.glob(pattern))
    if not paths:
        print(f"no dispatch dumps found under {args.dump_dir!r}", file=sys.stderr)
        return 1
    print(f"found {len(paths)} dispatch dump(s) under {args.dump_dir}")
    for path in paths:
        dispatch_id = os.path.basename(path).removesuffix(".json")
        inspect_one(dispatch_id, path)
    print(f"=== done — {len(paths)} dispatch(es) inspected ===")
    return 0


if __name__ == "__main__":
    sys.exit(main())
