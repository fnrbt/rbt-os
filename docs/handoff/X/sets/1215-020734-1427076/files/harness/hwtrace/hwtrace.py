#!/usr/bin/env python3
"""hwtrace: device-independent register/interrupt traces (format HWT1).

Real hardware traces come from vfio_trace.sh (QEMU vfio + serial trace events);
model traces from a fake device's register log.  Both become the same HWT1
text format, so the same tools summarise and compare them.

HWT1 format (one event per line, '#' lines are header/comments):
    # HWT1 key=value ...                      header: device, source, ...
    <t_us> <op> <space> <offset> <width> <value> [text]
  t_us    microseconds since the first event (float, 1 decimal)
  op      R / W     register read / write          (space = bar0..bar5, prph, cfg)
          IRQ       interrupt                      (offset = vector, value = data)
          MARK      phase marker from the guest    (text = name [args])
          MSG       guest console line (dmesg)     (text)
          EV        other event (reset, msix-enable ...)
  offset  hex, width in bytes, value hex ('-' when not applicable)

Commands:
  convert-vfio RUNDIR [-o OUT]          QEMU trace.log (+ serial markers) -> HWT1
  convert-model LOG [-o OUT]            fake model '--trace-regs' log -> HWT1
  scrub IN -o OUT [--mac MAC]... [--keep-msg RE]
                                        remove MAC addresses (register values + text);
                                        --keep-msg drops other guest console lines
  summary IN [--map MAP] [--decode D]   per-phase counts, registers, polls, IRQs
  seq IN [--phase P] [--map ..] [--decode ..]   collapsed access sequence (polls folded)
  diff A B [--phase P] [--map ..] [--decode ..] aligned diff of two collapsed sequences
  --decode iwl folds iwlwifi's indirect PRPH/MEM windows into 'prph'/'mem' accesses.

MAP files: '<space> <offset> <name>' per line (e.g. maps/iwlwifi.map).
"""
import argparse, collections, difflib, pathlib, re, sys

# --------------------------------------------------------------------- model
class Ev:
    __slots__ = ("t", "op", "space", "off", "width", "val", "text")
    def __init__(s, t, op, space="-", off=None, width=None, val=None, text=""):
        s.t, s.op, s.space, s.off, s.width, s.val, s.text = t, op, space, off, width, val, text
    def line(s):
        h = lambda v: "-" if v is None else f"0x{v:x}"
        w = "-" if s.width is None else str(s.width)
        return f"{s.t:.1f} {s.op} {s.space} {h(s.off)} {w} {h(s.val)}" + (f" {s.text}" if s.text else "")

def write(evs, header, out):
    f = open(out, "w") if out else sys.stdout
    f.write("# HWT1 " + " ".join(f"{k}={v}" for k, v in header.items()) + "\n")
    for e in evs: f.write(e.line() + "\n")
    if out: f.close()

def read(path, decode=None):
    header, evs = _read(path)
    if decode: evs = DECODERS[decode](evs)
    return header, evs

def _read(path):
    header, evs = {}, []
    for ln in open(path, errors="replace", newline="\n"):
        ln = ln.rstrip("\n")
        if ln.startswith("# HWT1"):
            header = dict(kv.split("=", 1) for kv in ln.split()[2:] if "=" in kv)
            continue
        if not ln or ln.startswith("#"): continue
        p = ln.split(" ", 6)
        x = lambda v: None if v == "-" else int(v, 16)
        evs.append(Ev(float(p[0]), p[1], p[2], x(p[3]), None if p[4] == "-" else int(p[4]), x(p[5]),
                      p[6] if len(p) > 6 else ""))
    return header, evs

# ------------------------------------------------------------- convert: vfio
TS = re.compile(r"^\d+@(\d+\.\d+):(\w+)\s+(.*)$")
def convert_vfio(rundir, out):
    rd = pathlib.Path(rundir)
    evs, t0, dev = [], None, "?"
    line_buf, line_t = [], None
    def T(s):
        nonlocal t0
        v = float(s) * 1e6
        if t0 is None: t0 = v
        return v - t0
    for ln in open(rd / "trace.log", errors="replace"):
        m = TS.match(ln.strip())
        if not m: continue
        t, ev, rest = T(m.group(1)), m.group(2), m.group(3)
        if ev == "vfio_region_read":
            mm = re.match(r"\((\S+):region(\d+)\+0x([0-9a-f]+), (\d+)\) = 0x([0-9a-f]+)", rest)
            if mm:
                dev = mm.group(1)
                evs.append(Ev(t, "R", f"bar{mm.group(2)}", int(mm.group(3), 16), int(mm.group(4)), int(mm.group(5), 16)))
        elif ev == "vfio_region_write":
            mm = re.match(r"\((\S+):region(\d+)\+0x([0-9a-f]+), 0x([0-9a-f]+), (\d+)\)", rest)
            if mm:
                dev = mm.group(1)
                evs.append(Ev(t, "W", f"bar{mm.group(2)}", int(mm.group(3), 16), int(mm.group(5)), int(mm.group(4), 16)))
        elif ev == "vfio_pci_read_config":
            mm = re.match(r"\((\S+), @0x([0-9a-f]+), len=0x([0-9a-f]+)\) 0x([0-9a-f]+)", rest)
            if mm: evs.append(Ev(t, "R", "cfg", int(mm.group(2), 16), int(mm.group(3), 16), int(mm.group(4), 16)))
        elif ev == "vfio_pci_write_config":
            mm = re.match(r"\((\S+), @0x([0-9a-f]+), 0x([0-9a-f]+), len=0x([0-9a-f]+)\)", rest)
            if mm: evs.append(Ev(t, "W", "cfg", int(mm.group(2), 16), int(mm.group(4), 16), int(mm.group(3), 16)))
        elif ev == "vfio_msi_interrupt":
            mm = re.match(r"\((\S+)\) vector (\d+) 0x([0-9a-f]+)/0x([0-9a-f]+)", rest)
            if mm: evs.append(Ev(t, "IRQ", "msi", int(mm.group(2)), None, int(mm.group(4), 16)))
        elif ev == "vfio_intx_interrupt":
            evs.append(Ev(t, "IRQ", "intx", 0, None, None))
        elif ev == "serial_write":
            mm = re.match(r"write addr 0x([0-9a-f]+) val 0x([0-9a-f]+)", rest)
            if mm and int(mm.group(1), 16) == 0:
                c = int(mm.group(2), 16)
                if line_t is None: line_t = t
                if c == 0x0a:
                    s = "".join(chr(c) if 32 <= c < 127 else "?" for c in line_buf).rstrip("?")
                    if s.startswith("@@HWT "): evs.append(Ev(line_t, "MARK", text=s[6:]))
                    elif s.strip(): evs.append(Ev(line_t, "MSG", text=s))
                    line_buf, line_t = [], None
                else:
                    line_buf.append(c)
        elif ev.startswith("vfio_"):
            evs.append(Ev(t, "EV", text=ev[5:] + " " + re.sub(r"\(\S+\)\s*", "", rest).strip()))
    host = (rd / "host.txt").read_text() if (rd / "host.txt").exists() else ""
    drv = re.search(r"driver=(\S+)", host)
    write(evs, {"source": "vfio", "device": dev, "host_driver": drv.group(1) if drv else "?"}, out)

# ------------------------------------------------------------ convert: model
def convert_model(log, out):
    """Fake model log: 'rd 0xOFF = 0xV @T', 'wr ...', 'wr8 ...', 'prph rd 0xA = 0xV @T', plus
    'notif'/'cmd' lines (kept as MSG).  T is the model's virtual time in us."""
    evs, last = [], 0.0
    pat = re.compile(r"(prph )?(rd|wr)(8)? 0x([0-9a-f]+) = 0x([0-9a-f]+)(?: @(\d+))?")
    for ln in open(log, errors="replace"):
        ln = ln.strip()
        m = pat.search(ln)
        mi = re.search(r"irq (msix|msi|intx) (\d+) @(\d+)", ln)
        if mi:
            last = float(mi.group(3))
            evs.append(Ev(last, "IRQ", "msi" if mi.group(1) != "intx" else "intx", int(mi.group(2))))
            continue
        if m and m.group(1): continue          # 'prph rd/wr': rebuilt by --decode from 0x448/0x450 ...
        if m:
            t = float(m.group(6)) if m.group(6) else last
            last = t
            evs.append(Ev(t, "R" if m.group(2) == "rd" else "W", "bar0",
                          int(m.group(4), 16), 1 if m.group(3) else 4, int(m.group(5), 16)))
        elif re.search(r"\] (cmd|notif|error|warn)", ln):
            evs.append(Ev(last, "MSG", text=ln.split("] ", 1)[-1]))
    t0 = evs[0].t if evs else 0
    for e in evs: e.t -= t0
    write(evs, {"source": "model", "log": pathlib.Path(log).name}, out)

# ------------------------------------------------------------------- scrub
MACRE = re.compile(r"\b([0-9a-fA-F]{2}[:-]){5}[0-9a-fA-F]{2}\b")
def scrub(inp, out, macs, keep_msg=None):
    header, evs = _read(inp)
    if keep_msg is not None:
        evs = [e for e in evs if e.op != "MSG" or re.search(keep_msg, e.text)]
    words = set()
    for m in macs:
        b = [int(x, 16) for x in re.split("[:-]", m)]
        # MAC fragments as the device exposes them in 32-bit registers (both byte orders)
        words |= {int.from_bytes(bytes(b[0:4]), "big"), int.from_bytes(bytes(b[0:4]), "little"),
                  int.from_bytes(bytes(b[2:6]), "big"), int.from_bytes(bytes(b[2:6]), "little"),
                  (b[4] << 8) | b[5], (b[5] << 8) | b[4]}
    n = 0
    for e in evs:
        if e.val is not None and e.val in words and e.op in ("R", "W"):
            e.val = 0x5c5c5c5c & ((1 << (8 * (e.width or 4))) - 1); n += 1
        if e.text and MACRE.search(e.text):
            e.text = MACRE.sub("xx:xx:xx:xx:xx:xx", e.text); n += 1
    header["scrubbed"] = f"mac-values+mac-text({n})"
    write(evs, header, out)
    print(f"scrubbed {n} event(s)", file=sys.stderr)

# ------------------------------------------------------------- decoders
def decode_iwl(evs, keep_raw=False):
    """iwlwifi indirect windows: HBUS_TARG_PRPH_{R,W}ADDR (0x448/0x444) + {R,W}DAT
    (0x450/0x44c) -> prph R/W; HBUS_TARG_MEM_{R,W}ADDR (0x40c/0x410) + {R,W}DAT
    (0x41c/0x418) -> mem R/W.  The address window events are dropped unless keep_raw."""
    out, raddr, waddr, mraddr, mwaddr = [], None, None, None, None
    for e in evs:
        if e.op in ("R", "W") and e.space == "bar0":
            o = e.off
            if e.op == "W" and o == 0x448: raddr = e.val & 0xFFFFF; (keep_raw and out.append(e)); continue
            if e.op == "W" and o == 0x444: waddr = e.val & 0xFFFFF; (keep_raw and out.append(e)); continue
            if e.op == "W" and o == 0x40c: mraddr = e.val; (keep_raw and out.append(e)); continue
            if e.op == "W" and o == 0x410: mwaddr = e.val; (keep_raw and out.append(e)); continue
            if e.op == "R" and o == 0x450 and raddr is not None:
                out.append(Ev(e.t, "R", "prph", raddr, 4, e.val)); continue
            if e.op == "W" and o == 0x44c and waddr is not None:
                out.append(Ev(e.t, "W", "prph", waddr, 4, e.val)); continue
            if e.op == "R" and o == 0x41c and mraddr is not None:
                out.append(Ev(e.t, "R", "mem", mraddr, 4, e.val)); mraddr += 4; continue
            if e.op == "W" and o == 0x418 and mwaddr is not None:
                out.append(Ev(e.t, "W", "mem", mwaddr, 4, e.val)); mwaddr += 4; continue
        out.append(e)
    return out

DECODERS = {"iwl": decode_iwl}

# --------------------------------------------------------------- analysis
def load_map(path):
    m = {}
    if path:
        for ln in open(path):
            p = ln.split("#")[0].split()
            if len(p) >= 3: m[(p[0], int(p[1], 16))] = p[2]
    return m

def name(mp, space, off):
    return mp.get((space, off)) or (f"{space}+0x{off:x}" if off is not None else space)

def phases(evs):
    """[(name, [events])]: 'pre' until the first MARK, then '<x>-begin'..'<x>-done' spans by name."""
    out, cur, nm = [], [], "pre"
    for e in evs:
        if e.op == "MARK":
            if cur: out.append((nm, cur))
            nm, cur = e.text.split()[0].removesuffix("-begin"), []
            continue
        cur.append(e)
    if cur: out.append((nm, cur))
    return out

def collapse(evs, mp):
    """Fold consecutive identical reads (a poll) into one entry with a count."""
    res, i = [], 0
    while i < len(evs):
        e = evs[i]
        if e.op in ("MSG", "MARK"): i += 1; continue
        if e.op == "R":
            j = i
            while j + 1 < len(evs) and evs[j + 1].op == "R" and evs[j + 1].space == e.space and evs[j + 1].off == e.off:
                j += 1
            if j > i:
                vals = [x.val for x in evs[i:j + 1]]
                res.append((f"POLL {name(mp, e.space, e.off)} x{j - i + 1} -> 0x{vals[-1]:x}", evs[j].t - e.t, e.t))
                i = j + 1; continue
            res.append((f"R {name(mp, e.space, e.off)} = 0x{e.val:x}", 0, e.t))
        elif e.op == "W": res.append((f"W {name(mp, e.space, e.off)} <- 0x{e.val:x}", 0, e.t))
        elif e.op == "IRQ": res.append((f"IRQ {e.space} v{e.off}", 0, e.t))
        else: res.append((f"EV {e.text}", 0, e.t))
        i += 1
    return res

def summary(inp, mp, dec=None):
    header, evs = read(inp, dec)
    print("# " + " ".join(f"{k}={v}" for k, v in header.items()))
    for nm, es in phases(evs):
        if not es: continue
        dur = (es[-1].t - es[0].t) / 1000
        c = collections.Counter(e.op for e in es)
        print(f"\n== phase {nm}: {dur:.1f} ms, " + ", ".join(f"{k} {v}" for k, v in sorted(c.items())))
        regs = collections.Counter((e.op, e.space, e.off) for e in es if e.op in ("R", "W"))
        for (op, sp, off), n in regs.most_common(12):
            print(f"   {n:6d} {op} {name(mp, sp, off)}")
        polls = [(s, d) for s, d, _ in collapse(es, mp) if s.startswith("POLL")]
        if polls:
            longest = sorted(polls, key=lambda p: -p[1])[:5]
            print("   polls: " + "; ".join(f"{s} ({d / 1000:.2f} ms)" for s, d in longest))
        irqs = [e for e in es if e.op == "IRQ"]
        if irqs:
            v = collections.Counter(e.off for e in irqs)
            print(f"   irqs: {len(irqs)} " + " ".join(f"v{k}:{n}" for k, n in sorted(v.items())))

def seq(inp, phase, mp, dec=None):
    _, evs = read(inp, dec)
    for nm, es in phases(evs):
        if phase and nm != phase: continue
        print(f"== {nm}")
        for s, d, t in collapse(es, mp):
            print(f"{t / 1000:10.3f} ms  {s}" + (f"  [{d / 1000:.2f} ms]" if d else ""))

def diff(a, b, phase, mp, dec=None):
    def lines(p):
        _, evs = read(p, dec)
        ps = phases(evs)
        sel = [es for nm, es in ps if not phase or nm == phase]
        out = []
        for es in sel:
            # values of polls are compared, poll counts are not (timing differs)
            out += [re.sub(r" x\d+ ", " ", s) for s, _, _ in collapse(es, mp)]
        return out
    for ln in difflib.unified_diff(lines(a), lines(b), a, b, lineterm="", n=2):
        print(ln)

def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sp = ap.add_subparsers(dest="cmd", required=True)
    p = sp.add_parser("convert-vfio"); p.add_argument("rundir"); p.add_argument("-o")
    p = sp.add_parser("convert-model"); p.add_argument("log"); p.add_argument("-o")
    p = sp.add_parser("scrub"); p.add_argument("inp"); p.add_argument("-o", required=True); p.add_argument("--mac", action="append", default=[])
    p.add_argument("--keep-msg", help="keep only guest console lines matching this regex")
    for c in ("summary", "seq", "diff"):
        p = sp.add_parser(c)
        if c == "diff": p.add_argument("a"); p.add_argument("b")
        else: p.add_argument("inp")
        if c != "summary": p.add_argument("--phase")
        p.add_argument("--map"); p.add_argument("--decode", choices=sorted(DECODERS))
    a = ap.parse_args()
    if a.cmd == "convert-vfio": convert_vfio(a.rundir, a.o)
    elif a.cmd == "convert-model": convert_model(a.log, a.o)
    elif a.cmd == "scrub": scrub(a.inp, a.o, a.mac, a.keep_msg)
    elif a.cmd == "summary": summary(a.inp, load_map(a.map), a.decode)
    elif a.cmd == "seq": seq(a.inp, a.phase, load_map(a.map), a.decode)
    elif a.cmd == "diff": diff(a.a, a.b, a.phase, load_map(a.map), a.decode)

if __name__ == "__main__":
    main()
