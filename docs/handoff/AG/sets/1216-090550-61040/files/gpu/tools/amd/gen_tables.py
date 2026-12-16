#!/usr/bin/env python3
"""Derive the AMD GCN opcode tables (gfx803 + gfx902) from LLVM itself.

For every encoding class and every opcode value we assemble one probe
instruction with distinctive register numbers in each field, let
llvm-objdump disassemble it, and turn the printed text back into a
template: the mnemonic plus an operand string where each field appears as
a placeholder {role:FW}  (F = v VGPR, s SGPR, x unified source, W = width
in dwords) or a literal (vcc, off, ...).  Modifiers (offset:, glc, clamp,
sdwa/dpp selectors, ...) are not part of the template; the printer adds
them from the decoded fields.

Output: gpu/src/Amd/AmdTables.fs (committed).  Regenerate with
    gpu/tools/amd/gen_tables.py [--check]
LLVM: $LLVM_BIN (default /usr/bin) llvm-mc + llvm-objdump; the version is
recorded in the generated file header.
"""
import os, re, subprocess, sys, tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
OUT = os.path.join(ROOT, "src", "Amd", "AmdTables.fs")
LLVM_BIN = os.environ.get("LLVM_BIN", "/usr/bin")
MC = os.path.join(LLVM_BIN, "llvm-mc")
OBJDUMP = os.path.join(LLVM_BIN, "llvm-objdump")
NOP = 0xBF800000

# probe register numbers (role -> (file, number))
V = 256  # vgpr offset in 9-bit source fields


def f(val, lo):
    return (val & 0xFFFFFFFF) << lo


def subsets(opt):
    """All subsets of the optional roles, largest first."""
    out = []
    for m in range(1 << len(opt)):
        out.append([r for i, r in enumerate(opt) if m >> i & 1])
    out.sort(key=lambda s: -len(s))
    return out


def variants(kind, op, opt, build, roles):
    """Yield one probe per subset of optional fields (absent fields are 0)."""
    for i, s in enumerate(subsets(opt)):
        yield kind, op, i, build(set(s)), roles


def probes(gen):
    """Yield (kind, op, variant, words, roles); roles maps (file, num) -> 'role:F'."""
    g9 = gen == 9
    # scalar ---------------------------------------------------------------
    for op in range(0x60):
        yield from variants("SOP2", op, ["d", "a", "b"], lambda s, op=op:
            [f(2, 30) | f(op, 23) | f(10 if "d" in s else 0, 16) | f(30 if "b" in s else 0, 8) | (20 if "a" in s else 0)],
            {("s", 10): "sdst:s", ("s", 20): "ssrc0:x", ("s", 30): "ssrc1:x"})
    for op in range(0x1C):
        yield from variants("SOPK", op, ["d", "l"], lambda s, op=op:
            [f(0xB, 28) | f(op, 23) | f(10 if "d" in s else 0, 16) | 0x1234] + ([0x56789] if "l" in s else []),
            {("s", 10): "sdst:s"})
    for op in range(256):
        yield from variants("SOP1", op, ["d", "a"], lambda s, op=op:
            [f(0x17D, 23) | f(10 if "d" in s else 0, 16) | f(op, 8) | (20 if "a" in s else 0)],
            {("s", 10): "sdst:s", ("s", 20): "ssrc0:x"})
    for op in range(128):
        yield from variants("SOPC", op, ["a", "b"], lambda s, op=op:
            [f(0x17E, 23) | f(op, 16) | f(30 if "b" in s else 0, 8) | (20 if "a" in s else 0)],
            {("s", 20): "ssrc0:x", ("s", 30): "ssrc1:x"})
    for op in range(128):
        yield from variants("SOPP", op, ["i"], lambda s, op=op:
            [f(0x17F, 23) | f(op, 16) | (0x1234 if "i" in s else 0)], {})
    for op in range(256):
        yield from variants("SMEM", op, ["d", "b"], lambda s, op=op:
            [f(0x30, 26) | f(op, 18) | f(1, 17) | f(16 if "d" in s else 0, 6) | (6 if "b" in s else 0), 0x1234],
            {("s", 16): "sdata:s", ("s", 12): "sbase:s"})
    # vector ALU -----------------------------------------------------------
    for op in range(0x3E):
        yield from variants("VOP2", op, ["l"], lambda s, op=op:
            [f(op, 25) | f(10, 17) | f(20, 9) | (V + 30)] + ([0x56789] if "l" in s else []),
            {("v", 10): "vdst:v", ("v", 20): "vsrc1:v", ("v", 30): "src0:x"})
    for op in range(256):
        yield from variants("VOP1", op, ["d", "a"], lambda s, op=op:
            [f(0x3F, 25) | f(10 if "d" in s else 0, 17) | f(op, 9) | ((V + 30) if "a" in s else 0)],
            {("v", 10): "vdst:v", ("s", 10): "vdst:s", ("v", 30): "src0:x"})
    for op in range(256):
        yield "VOPC", op, 0, [f(0x3E, 25) | f(op, 17) | f(20, 9) | (V + 30)], \
            {("v", 20): "vsrc1:v", ("v", 30): "src0:x"}
    roles3 = {("v", 10): "vdst:v", ("s", 10): "vdst:s", ("v", 30): "src0:x", ("v", 40): "src1:x",
              ("v", 50): "src2:x", ("s", 12): "sdst:s", ("s", 14): "src2:x"}
    for op in range(1024):
        def b3(s, op=op, sd=0, s2=14):
            w1 = ((V + 30) if "a" in s else 0) | f((V + 40) if "b" in s else 0, 9) | f(s2 if "c" in s else 0, 18)
            return [f(0x34, 26) | f(op, 16) | f(sd, 8) | (10 if "d" in s else 0), w1]
        yield from variants("VOP3", op, ["d", "a", "b", "c"], b3, roles3)
        yield from variants("VOP3B", op, ["d", "a", "b", "c"], lambda s, op=op: b3(s, op, 12, 14), roles3)
    if g9:
        for op in range(128):
            def bp(s, op=op):
                w0 = f(0x1A7, 23) | f(op, 16) | f(1, 14) | (10 if "d" in s else 0)
                w1 = ((V + 30) if "a" in s else 0) | f((V + 40) if "b" in s else 0, 9) | f(14 if "c" in s else 0, 18) | f(3, 27)
                return [w0, w1]
            yield from variants("VOP3P", op, ["d", "a", "b", "c"], bp, roles3)
    # SDWA / DPP forms of VOP1/VOP2/VOPC
    sdwa = 30 | f(6, 8) | f(6, 16) | f(6, 24)   # src0=v30, dst_sel/src0_sel/src1_sel DWORD
    sdwac = 30 | f(6, 16) | f(6, 24)            # VOPC: sdst=vcc
    dpp = 30 | f(0x101, 8) | f(0xF, 24) | f(0xF, 28)  # row_shl:1, masks 0xf
    for op in range(0x3E):
        yield "VOP2_SDWA", op, 0, [f(op, 25) | f(10, 17) | f(20, 9) | 0xF9, sdwa], \
            {("v", 10): "vdst:v", ("v", 20): "vsrc1:v", ("v", 30): "src0:x"}
        yield "VOP2_DPP", op, 0, [f(op, 25) | f(10, 17) | f(20, 9) | 0xFA, dpp], \
            {("v", 10): "vdst:v", ("v", 20): "vsrc1:v", ("v", 30): "src0:v"}
    for op in range(256):
        yield "VOP1_SDWA", op, 0, [f(0x3F, 25) | f(10, 17) | f(op, 9) | 0xF9, sdwa & 0xFFFF], \
            {("v", 10): "vdst:v", ("v", 30): "src0:x"}
        yield "VOP1_DPP", op, 0, [f(0x3F, 25) | f(10, 17) | f(op, 9) | 0xFA, dpp], \
            {("v", 10): "vdst:v", ("v", 30): "src0:v"}
        yield "VOPC_SDWA", op, 0, [f(0x3E, 25) | f(op, 17) | f(20, 9) | 0xF9, sdwac], \
            {("v", 20): "vsrc1:v", ("v", 30): "src0:x"}
    # memory ---------------------------------------------------------------
    for op in range(256):
        yield from variants("DS", op, ["d", "a", "x", "y"], lambda s, op=op:
            [f(0x36, 26) | f(op, 17), (20 if "a" in s else 0) | f(30 if "x" in s else 0, 8) | f(40 if "y" in s else 0, 16) | f(10 if "d" in s else 0, 24)],
            {("v", 10): "vdst:v", ("v", 20): "addr:v", ("v", 30): "data0:v", ("v", 40): "data1:v"})
    froles = {("v", 10): "vdst:v", ("v", 20): "addr:v", ("v", 30): "data:v", ("s", 10): "saddr:s"}
    def fl(seg, saddr, s, op):
        w0 = f(0x37, 26) | f(op, 18) | (f(seg, 14) if g9 else 0)
        w1 = (20 if "a" in s else 0) | f(30 if "x" in s else 0, 8) | f(10 if "d" in s else 0, 24) | (f(saddr, 16) if g9 else 0)
        return [w0, w1]
    for op in range(128):
        yield from variants("FLAT", op, ["d", "a", "x"], lambda s, op=op: fl(0, 0, s, op), froles)
        if g9:
            yield from variants("SCRATCH", op, ["d", "a", "x"], lambda s, op=op: fl(1, 0x7F, s, op), froles)
            yield from variants("SCRATCH_S", op, ["d", "x"], lambda s, op=op: fl(1, 10, s, op), froles)
            yield from variants("GLOBAL", op, ["d", "a", "x"], lambda s, op=op: fl(2, 0x7F, s, op), froles)
            yield from variants("GLOBAL_S", op, ["d", "a", "x"], lambda s, op=op: fl(2, 10, s, op), froles)
    for op in range(128):
        # MUBUF: offen=1, srsrc=s[12:15], soffset=s20, vaddr=v20, vdata=v30
        yield from variants("MUBUF", op, ["x"], lambda s, op=op:
            [f(0x38, 26) | f(op, 18) | f(1, 12), 20 | f(30 if "x" in s else 0, 8) | f(3, 16) | f(20, 24)],
            {("v", 20): "vaddr:v", ("v", 30): "vdata:v", ("s", 12): "srsrc:s", ("s", 20): "soffset:x"})


TOK = re.compile(r"^([vs])(?:(\d+)|\[(\d+):(\d+)\])$")
MODIFIER = re.compile(r"^(offset\d?:|dst_sel:|dst_unused:|src[01]_sel:|op_sel|op_sel_hi|neg_lo|neg_hi|row_|quad_perm|"
                      r"bank_mask|bound_ctrl|wave_|row_mask|glc|slc|gds|offen|idxen|lds|clamp|mul:|div:|nv|"
                      r"format:|dfmt|nfmt|tfe)")


def template(text, roles):
    mnem, _, ops = text.strip().partition(" ")
    invalid = "/*Invalid" in ops
    ops = re.sub(r"/\*.*?\*/", "", ops)
    # cut trailing modifiers (first space-separated token that is one)
    toks = ops.split(" ")
    keep = []
    for t in toks:
        if t and MODIFIER.match(t):
            break
        keep.append(t)
    ops = " ".join(keep).strip().rstrip(",")
    out = []
    for head in [o.strip() for o in ops.split(",")] if ops else []:
        m = TOK.match(head)
        if m:
            file = m.group(1)
            lo = int(m.group(2) or m.group(3))
            hi = int(m.group(2) or m.group(4))
            role = roles.get((file, lo))
            if invalid and role is None:
                return None
            if role:
                head = "{%s%d}" % (role, hi - lo + 1)
        elif head in ("4660", "0x1234"):
            head = "{simm16:%s}" % ("d" if head == "4660" else "h")
        elif head == "0x56789":
            head = "{lit}"
        out.append(head)
    return mnem, ", ".join(out)


def run_llvm(gen, items):
    cpu = "gfx902" if gen == 9 else "gfx803"
    with tempfile.TemporaryDirectory(dir=os.environ.get("TMPDIR")) as td:
        s = os.path.join(td, "p.s")
        o = os.path.join(td, "p.o")
        offs = []
        words = []
        for (_, _, _, ws, _) in items:
            offs.append(len(words) * 4)
            words.extend(ws)
            words.extend([NOP, NOP, NOP])
        with open(s, "w") as fh:
            fh.write(".text\n")
            for i in range(0, len(words), 8):
                fh.write(".long " + ",".join("0x%08x" % w for w in words[i:i + 8]) + "\n")
        subprocess.run([MC, "-triple=amdgcn-amd-amdhsa", "-mcpu=" + cpu, "-filetype=obj", s, "-o", o], check=True)
        dis = subprocess.run([OBJDUMP, "-d", "--mcpu=" + cpu, o], check=True, capture_output=True, text=True).stdout
    at = {}
    for line in dis.splitlines():
        if "//" not in line:
            continue
        text, _, rest = line.rpartition("//")
        m = re.match(r"\s*([0-9A-Fa-f]+):\s*((?:[0-9A-F]{8}\s*)+)", rest)
        if not m:
            continue
        off = int(m.group(1), 16)
        nwords = len(m.group(2).split())
        at[off] = (text.strip(), nwords)
    res = []
    for (item, off) in zip(items, offs):
        t = at.get(off)
        if t is None or t[0].startswith(".long") or t[0].startswith("<unknown>"):
            res.append(None)
        else:
            res.append(t)
    return res


def llvm_version():
    out = subprocess.run([MC, "--version"], capture_output=True, text=True).stdout
    m = re.search(r"LLVM version ([\d.]+)", out)
    return m.group(1) if m else "?"


def build():
    rows = []
    for gen in (8, 9):
        items = list(probes(gen))
        res = run_llvm(gen, items)
        best = {}   # (kind, op) -> (variant, mnem, ops)
        allv = {}
        for (kind, op, var, ws, roles), r in zip(items, res):
            if r is None:
                continue
            text, nwords = r
            if nwords != len(ws):
                continue  # decoder consumed a different length: not this probe's form
            t = template(text, roles)
            if t is None or "attr" in t[1]:
                continue
            mnem, ops = t
            allv.setdefault((kind, op), []).append((var, mnem, ops))
            if (kind, op) not in best or var < best[(kind, op)][0]:
                best[(kind, op)] = (var, mnem, ops)
        for (kind, op), (var, mn, ops) in sorted(best.items()):
            if kind == "VOP3":
                b = best.get(("VOP3B", op))
                if b and "{sdst" in b[2]:
                    continue
            if kind == "VOP3B" and "{sdst" not in ops:
                continue
            if kind == "VOP3" and "{sdst" in ops:
                continue  # an invalid-operand probe (v_mqsad_u32_u8): not modelled
            if kind == "SOPP" and "{simm16" in ops:
                # optional immediate: the zero form prints nothing
                if any(v[2] == "" for v in allv[(kind, op)]):
                    ops = ops.replace("}", "?}")
            rows.append((gen, kind, op, mn, ops))
    return rows


def render(rows):
    ver = llvm_version()
    lines = [
        "// GENERATED by gpu/tools/amd/gen_tables.py from LLVM %s (llvm-mc + llvm-objdump)." % ver,
        "// Do not edit. One row per (generation, encoding kind, opcode): mnemonic and",
        "// operand template ({role:FW}: F = v VGPR, s SGPR, x unified source; W = dwords).",
        "module Gpu.Amd.AmdTables",
        "",
        "let llvmVersion = \"%s\"" % ver,
        "",
        "/// (gen, kind, op, mnemonic, operand template)",
        "let rows : (int * string * int * string * string) [] = [|",
    ]
    for (gen, kind, op, mn, ops) in rows:
        lines.append('    %d, "%s", 0x%03x, "%s", "%s"' % (gen, kind, op, mn, ops.replace("\\", "\\\\").replace('"', '\\"')))
    lines.append("|]")
    return "\n".join(lines) + "\n"


def main():
    text = render(build())
    if "--check" in sys.argv:
        cur = open(OUT).read() if os.path.exists(OUT) else ""
        if cur != text:
            print("gen_tables: %s is stale (regenerate)" % OUT)
            sys.exit(1)
        print("gen_tables: up to date")
        return
    if "--stdout" in sys.argv:
        sys.stdout.write(text)
        return
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w") as fh:
        fh.write(text)
    print("gen_tables: wrote %s" % OUT)


if __name__ == "__main__":
    main()
