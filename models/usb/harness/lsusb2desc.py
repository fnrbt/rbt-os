#!/usr/bin/env python3
"""Rebuild raw USB descriptor bytes from a verbatim `lsusb -v` dump.

lsusb prints every field of every descriptor in wire order; the field name
prefix gives its width (b/i = 1, w/id/bcd = 2, t = 3, dw = 4, guid = 16; bm
and bma depend on the descriptor).  We re-encode each descriptor, check the
result against its bLength, and truncate where lsusb over-read a short
descriptor (it prints "Warning: Descriptor too short" and then decodes
bytes of the next one).

Output: an F# source file with the device descriptor, the configuration
descriptor set, the BOS (if any), the device qualifier fields we can derive,
and the string table (index -> text, where lsusb printed text), plus a
summary on stderr.

usage: lsusb2desc.py DUMP --module NAME --out FILE.fs [--string N=TEXT]...
"""
import argparse
import re
import sys

FIELD = re.compile(r"^(\s+)((?:bma|ba|bm|b|dw|w|i|id|bcd|guid|t)[A-Z][A-Za-z0-9]*"
                   r"|MaxPower|CapabilityData|PlatformCapabilityUUID|wTotalLength)"
                   r"\s*(\[\s*\d+\]|\(\s*\d+\))?\s+(.*)$")
HEAD = re.compile(r"^(\s*)([A-Z][^:]*):\s*$")


def guid_bytes(s):
    s = s.strip("{}")
    p = s.split("-")
    b = bytes.fromhex(p[0])[::-1] + bytes.fromhex(p[1])[::-1] + bytes.fromhex(p[2])[::-1]
    return b + bytes.fromhex(p[3]) + bytes.fromhex(p[4])


def parse_num(v):
    tok = v.split()[0]
    if tok.startswith("{"):
        return tok
    if tok.endswith("MHz"):
        return int(round(float(tok[:-3]) * 1e6))
    if tok.endswith("mA"):
        return int(tok[:-2])
    if tok.startswith("0x"):
        return int(tok, 16)
    if re.fullmatch(r"\d+\.\d+", tok):        # bcd x.yy
        a, b = tok.split(".")
        return (int(a) << 8) | int(b, 16)
    return int(tok)


def blocks(lines):
    """Yield (title, [(name, idx, raw)], raw_bytes_or_None) per descriptor."""
    cur = None
    for ln in lines:
        if ln.startswith("#"):
            continue
        m = HEAD.match(ln)
        if m:
            if cur:
                yield cur
            cur = [m.group(2), [], None, len(m.group(1))]
            continue
        if cur is None:
            continue
        u = re.match(r"^\s+\*\* UNRECOGNIZED:\s+(.*)$", ln)
        if u:
            yield cur
            yield ["UNRECOGNIZED", [], bytes.fromhex(u.group(1).replace(" ", "")), 0]
            cur = None
            continue
        if "Warning: Descriptor too short" in ln:
            cur[1].append(("__short__", None, ""))
            continue
        f = FIELD.match(ln)
        if f:
            cur[1].append((f.group(2), f.group(3), f.group(4)))
    if cur:
        yield cur


# UAC2 (bInterfaceProtocol IP_VERSION_02_00 on an audio interface): its
# class-specific bm* fields are 1, 2 or 4 bytes wide by descriptor, and lsusb
# prints each with exactly that many hex digits (bmChannelConfig 0x00000003,
# terminal bmControls 0x0004, clock bmControls 0x07, bmaControls 0x0000000c).
UAC2 = {"on": False}


def encode(title, fields, raw, strings, speed_ma=2):
    if raw is not None:
        return raw
    out = bytearray()
    ctrl_size = None
    for name, idx, val in fields:
        if name == "__short__":
            continue
        if name.startswith("i") and not name.startswith("id") and val.split():
            n = parse_num(val)
            rest = val.split(None, 1)
            if n and len(rest) > 1:
                strings.setdefault(n, rest[1].strip())
        if name == "bControlSize":
            ctrl_size = parse_num(val)
        if name == "MaxPower":
            out.append(parse_num(val) // speed_ma)
            continue
        if name.startswith("guid") or name == "PlatformCapabilityUUID":
            out += guid_bytes(val.split()[0])
            continue
        v = parse_num(val)
        if name.startswith("dw"):
            w = 4
        elif name.startswith("t"):
            w = 3
        elif name.startswith(("w", "id", "bcd")):
            w = 2
        elif UAC2["on"] and name.startswith("bm") and val.split()[0].startswith("0x"):
            w = (len(val.split()[0]) - 2 + 1) // 2
        elif name in ("bmControls",) and idx is None:
            w = ctrl_size or 1
        elif name == "bmaControls":
            w = ctrl_size or 1
        elif name == "bmHint":
            w = 2
        else:
            w = 1
        out += int(v).to_bytes(w, "little")
    return bytes(out)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("dump")
    ap.add_argument("--module", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--string", action="append", default=[], help="N=TEXT override")
    ap.add_argument("--fix-total", action="store_true",
                    help="set wTotalLength to the rebuilt size (dump lost bytes)")
    ap.add_argument("--guid", action="append", default=[],
                    help="OLD=NEW guid substitution (anonymised dumps)")
    a = ap.parse_args()
    lines = open(a.dump, encoding="utf-8", errors="replace").read().splitlines()
    subst = {}
    for g in a.guid:
        o, n = g.split("=")
        subst[o.strip("{}").lower()] = n.strip("{}").lower()

    def fix(lines):
        for ln in lines:
            for o, n in subst.items():
                ln = re.sub("{" + o + "}", "{" + n + "}", ln, flags=re.I)
            yield ln

    strings = {}
    dev = None
    cfg = bytearray()
    bos = bytearray()
    where = None
    vc_if = False
    saw_cs_ep = False
    pending_cs = None
    for title, fields, raw, _ind in blocks(list(fix(lines))):
        b = encode(title, fields, raw, strings)
        if raw is None:
            blen = next((parse_num(v) for n, _, v in fields if n == "bLength"), None)
            if blen is not None and blen != len(b):
                short = any(n == "__short__" for n, _, _ in fields)
                if len(b) > blen:
                    print(f"note: {title}: {len(b)} bytes rebuilt, bLength {blen}"
                          f"{' (lsusb: too short)' if short else ''}; truncated", file=sys.stderr)
                    b = b[:blen]
                else:
                    sys.exit(f"error: {title}: rebuilt {len(b)} < bLength {blen}: {b.hex()}")
        if title == "Device Descriptor":
            dev = b
            where = "cfg"
            continue
        if title == "Binary Object Store Descriptor":
            if pending_cs is not None:
                cfg += pending_cs
                pending_cs = None
            where = "bos"
        if title in ("Device Qualifier (for other device speed)", "Device Status"):
            where = None
            continue
        if title == "Interface Descriptor":
            vc_if = len(b) >= 7 and b[5] == 14 and b[6] == 1
            UAC2["on"] = len(b) >= 8 and b[5] == 1 and b[7] == 0x20
        if title == "VideoControl Endpoint Descriptor":
            saw_cs_ep = True
        if where == "cfg":
            # UVC 1.x 3.8.2.2: the VC interrupt endpoint is followed by a
            # 5-byte class-specific endpoint descriptor (CS_ENDPOINT,
            # EP_INTERRUPT, wMaxTransferSize).  Older lsusb does not print it;
            # pending_cs is emitted before the next descriptor unless lsusb
            # printed one itself.
            if pending_cs is not None and title != "VideoControl Endpoint Descriptor":
                cfg += pending_cs
                print(f"note: inserted VC CS_ENDPOINT {pending_cs.hex()}", file=sys.stderr)
            pending_cs = None
            if title == "Endpoint Descriptor" and vc_if and len(b) >= 7 and (b[3] & 3) == 3:
                pending_cs = bytes([5, 0x25, 3, b[4], b[5]])
            cfg += b
        elif where == "bos":
            bos += b
    if pending_cs is not None:
        cfg += pending_cs
    for s in a.string:
        n, t = s.split("=", 1)
        strings[int(n)] = t
    total = cfg[2] | (cfg[3] << 8)
    if total != len(cfg) and a.fix_total:
        print(f"note: wTotalLength {total} -> {len(cfg)} (--fix-total)", file=sys.stderr)
        cfg[2] = len(cfg) & 0xff
        cfg[3] = len(cfg) >> 8
    elif total != len(cfg):
        sys.exit(f"error: wTotalLength {total} != rebuilt {len(cfg)}")
    if bos:
        bt = bos[2] | (bos[3] << 8)
        if bt != len(bos):
            sys.exit(f"error: BOS wTotalLength {bt} != rebuilt {len(bos)}")

    def arr(b):
        rows = [" ".join(f"0x{x:02x}uy;" for x in b[i:i + 16]) for i in range(0, len(b), 16)]
        return "\n        ".join(rows)

    with open(a.out, "w") as f:
        f.write(f"""/// GENERATED by models/usb/harness/lsusb2desc.py from a verbatim lsusb -v dump
/// ({a.dump.split('/')[-1]}); do not edit by hand.  Byte-exact descriptors of
/// the reference device; the model derives its formats, frames, units and
/// alternate settings from these bytes.
namespace FakeUsb.Profiles

module {a.module} =
    let device : byte[] =
      [|
        {arr(dev)}
      |]
    let config : byte[] =
      [|
        {arr(cfg)}
      |]
    let bos : byte[] =
      [|
        {arr(bos)}
      |]
    let strings : (int * string) list =
      [
""")
        for n in sorted(strings):
            t = strings[n].replace("\\", "\\\\").replace('"', '\\"')
            f.write(f"        ({n}, \"{t}\")\n")
        f.write("      ]\n")
    print(f"{a.module}: device {len(dev)} B, config {len(cfg)} B, bos {len(bos)} B, "
          f"{len(strings)} strings", file=sys.stderr)


if __name__ == "__main__":
    main()
