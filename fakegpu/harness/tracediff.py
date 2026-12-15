#!/usr/bin/env python3
"""Compare fake-GPU JSONL traces (--trace-jsonl) from Linux i915 runs.

Subcommands
-----------
diff A B        Compare trace B (e.g. F# backend) against reference A (Python).
                * Writes: the ordered stream of BAR/config writes is aligned by
                  (region, off).  Consecutive identical writes are collapsed and
                  writes to excluded registers dropped first, so polling and
                  IRQ-ack timing noise doesn't mask real divergence.  Reports
                  the first divergence with context.
                * Per-register write values: registers whose collapsed
                  write-value sequence differs.
                * Per-register read values: registers whose collapsed
                  read-value sequence differs (what the backend *returned*).
                Registers listed in the nondeterministic file are excluded
                from the read comparison (and from write alignment with
                --exclude-nondet-writes).
                Exit 0 if no divergences, 1 otherwise.
nondet T1 T2..  Derive the nondeterministic register set from N traces of the
                same backend: registers whose collapsed read-value sequence
                differs between any two runs.  Writes the
                nondeterministic_regs.txt format to stdout.
stats T         Event counts / per-region summary for one trace.

Register key = (region, off); region uses VFIO indices (0..5 BARs, 7 = PCI
config).  Accesses that overlap but use different (off, len) are distinct keys.

nondeterministic_regs.txt format: one register per line,
"<region> <off-hex> [# comment]"; '#' lines are comments.
"""
import argparse
import collections
import difflib
import json
import subprocess
import os
import sys

ACCESS_EVS = ("read", "write", "cfg_read", "cfg_write")
READ_EVS = ("read", "cfg_read")
WRITE_EVS = ("write", "cfg_write")

# Coarse names for the registers the model cares about (for readable output).
REG_NAMES = {
    0x190010: "GEN11_GFX_MSTR_IRQ",
    0x44200: "GEN11_DISPLAY_INT_CTL",
    0x44400: "DE_PIPE_ISR(A)", 0x44404: "DE_PIPE_IMR(A)",
    0x44408: "DE_PIPE_IIR(A)", 0x4440C: "DE_PIPE_IER(A)",
    0x44410: "DE_PIPE_ISR(B)", 0x44414: "DE_PIPE_IMR(B)",
    0x44418: "DE_PIPE_IIR(B)", 0x4441C: "DE_PIPE_IER(B)",
    0x44420: "DE_PIPE_ISR(C)", 0x44424: "DE_PIPE_IMR(C)",
    0x44428: "DE_PIPE_IIR(C)", 0x4442C: "DE_PIPE_IER(C)",
    0x70000: "PIPEDSL(A)", 0x71000: "PIPEDSL(B)", 0x72000: "PIPEDSL(C)",
    0x70040: "PIPEFRAME(A)", 0x71040: "PIPEFRAME(B)", 0x72040: "PIPEFRAME(C)",
    0x70044: "PIPEFRAMEPIXEL(A)", 0x71044: "PIPEFRAMEPIXEL(B)",
    0x72044: "PIPEFRAMEPIXEL(C)",
    0x138124: "PCU_MAILBOX_DATA", 0x138128: "PCU_MAILBOX_DATA1",
    0x13812C: "PCU_MAILBOX",
    0x42000: "SKL_FUSE_STATUS", 0x108040: "GEN12_GGC",
    0x1080C0: "GEN6_DSMBASE",
    0xD50: "FORCEWAKE_ACK_MEDIA_VDBOX0", 0xD58: "FORCEWAKE_ACK_MEDIA_VDBOX2",
    0xD70: "FORCEWAKE_ACK_MEDIA_VEBOX0", 0xD84: "FORCEWAKE_ACK_RENDER",
    0x130044: "FORCEWAKE_ACK_GT",
    0xA188: "FORCEWAKE_GT", 0xA278: "FORCEWAKE_RENDER",
    0xA540: "FORCEWAKE_MEDIA_VDBOX0", 0xA548: "FORCEWAKE_MEDIA_VDBOX2",
    0xA560: "FORCEWAKE_MEDIA_VEBOX0",
    0x70180: "PLANE_CTL(A,1)", 0x7019C: "PLANE_SURF(A,1)", 0x70008: "TRANSCONF(A)",
    0x64010: "DDI_AUX_CTL(A)", 0x64014: "DDI_AUX_DATA(A)",
}


def reg_name(region, off):
    if region == 7:
        return f"cfg+0x{off:x}"
    base = f"bar{region}+0x{off:x}"
    if region == 0:
        if off in REG_NAMES:
            return f"{base} ({REG_NAMES[off]})"
        if off >= 0x800000:
            return f"{base} (GGTT PTE {(off - 0x800000) // 8:#x})"
    return base


def load(path):
    events = []
    if not os.path.exists(path) and os.path.exists(path + ".zst"):
        # committed compressed (reference/linux_i915.jsonl.zst): unpack on demand
        subprocess.run(["zstd", "-d", "-q", "-f", path + ".zst", "-o", path], check=True)
    with open(path, encoding="utf-8") as fp:
        for lineno, line in enumerate(fp, 1):
            line = line.strip()
            if not line:
                continue
            try:
                events.append(json.loads(line))
            except json.JSONDecodeError as ex:
                print(f"{path}:{lineno}: bad json ({ex}); stopping read", file=sys.stderr)
                break
    return events


GGTT_EXACT = False


def value_of(ev):
    # Hashed (bulk) accesses carry sha256 instead of val.
    val = ev.get("val", "sha256:" + ev.get("sha256", "?"))
    # GGTT PTE writes carry guest-physical page addresses, which depend on
    # the guest's page allocator and differ run to run; by default compare
    # only the PTE flag bits [11:0].  --ggtt-exact disables this.
    if (not GGTT_EXACT and ev.get("region") == 0 and ev.get("off", 0) >= 0x800000
            and ev.get("ev") in ("write", "dsb_mmio") and not val.startswith("sha256:")):
        flags = int.from_bytes(bytes.fromhex(val), "little") & 0xFFF
        return f"{flags:02x}" + "00" * (max(len(val) // 2, 1) - 1)
    return val


def le_int(hexval):
    if hexval.startswith("sha256:"):
        return None
    return int.from_bytes(bytes.fromhex(hexval), "little") if hexval else 0


def fmt_val(hexval):
    v = le_int(hexval)
    return hexval if v is None else f"0x{v:x}"


def load_nondet(path):
    keys = set()
    if not path:
        return keys
    try:
        fp = open(path, encoding="utf-8")
    except FileNotFoundError:
        print(f"note: nondeterministic file {path} not found; nothing excluded", file=sys.stderr)
        return keys
    with fp:
        for line in fp:
            line = line.split("#", 1)[0].strip()
            if not line:
                continue
            parts = line.split()
            keys.add((int(parts[0], 0), int(parts[1], 16)))
    return keys


def collapse(seq):
    out = []
    for item in seq:
        if not out or out[-1] != item:
            out.append(item)
    return out


def per_reg(events, evs):
    regs = collections.defaultdict(list)
    for ev in events:
        if ev.get("ev") in evs:
            regs[(ev["region"], ev["off"])].append(value_of(ev))
    return {k: collapse(v) for k, v in regs.items()}


def skipped(key, args):
    if args.skip_ggtt and key[0] == 0 and key[1] >= 0x800000:
        return True
    return key[0] in args.skip_region


def write_stream(events, exclude, args, evs=WRITE_EVS):
    out = []
    for ev in events:
        if ev.get("ev") not in evs:
            continue
        key = (ev["region"], ev["off"])
        if key in exclude or skipped(key, args):
            continue
        item = (key, value_of(ev), ev)
        if out and out[-1][0] == item[0] and out[-1][1] == item[1]:
            continue
        out.append(item)
    return out


def describe_seq_divergence(a, b, idx, context):
    lines = []
    lo = max(0, idx - context)
    for i in range(lo, idx + context + 1):
        la = a[i] if i < len(a) else None
        lb = b[i] if i < len(b) else None
        mark = ">>" if i == idx else "  "
        sa = f"{reg_name(*la[0])} = {fmt_val(la[1])} (seq {la[2]['seq']})" if la else "<end>"
        sb = f"{reg_name(*lb[0])} = {fmt_val(lb[1])} (seq {lb[2]['seq']})" if lb else "<end>"
        lines.append(f"{mark} [{i}] A: {sa}\n{mark}      B: {sb}")
    return "\n".join(lines)


def cmd_diff(args):
    global GGTT_EXACT
    GGTT_EXACT = args.ggtt_exact
    a_ev = load(args.a)
    b_ev = load(args.b)
    nondet = load_nondet(args.nondet)
    exclude_w = load_nondet(args.nondet_writes)
    if args.exclude_nondet_writes:
        exclude_w |= nondet
    print(f"excluding {len(nondet)} nondeterministic read regs, {len(exclude_w)} write regs; "
          f"GGTT PTE compare: {'exact' if GGTT_EXACT else 'flags only'}")
    rc = 0

    print(f"A={args.a}: {len(a_ev)} events  B={args.b}: {len(b_ev)} events")
    for path, evs in ((args.a, a_ev), (args.b, b_ev)):
        fin = [e for e in evs if e.get("ev") == "finish"]
        if fin:
            print(f"  {path}: finish passed={fin[-1].get('passed')} checksum={fin[-1].get('checksum')}")

    # 1. ordered write stream
    for title, evs in (("MMIO/config write stream", WRITE_EVS), ("DSB-applied write stream", ("dsb_mmio",))):
        wa = write_stream(a_ev, exclude_w, args, evs)
        wb = write_stream(b_ev, exclude_w, args, evs)
        first = None
        for i in range(min(len(wa), len(wb))):
            if wa[i][0] != wb[i][0] or wa[i][1] != wb[i][1]:
                first = i
                break
        if first is None and len(wa) != len(wb):
            first = min(len(wa), len(wb))
        print(f"\n== {title} (collapsed): A={len(wa)} B={len(wb)}")
        if first is None:
            print("identical")
        else:
            # Set of distinct (register, value) writes: robust to how polling /
            # retries collapse under a different interleaving.
            ma = collections.Counter(set((k, v) for k, v, _ in wa))
            mb = collections.Counter(set((k, v) for k, v, _ in wb))
            same_multiset = ma == mb
            if not same_multiset or args.strict_order:
                rc = 1
            kind = "register" if (first < len(wa) and first < len(wb) and wa[first][0] != wb[first][0]) else "value/length"
            print(f"first divergence at write #{first} ({kind}):")
            print(describe_seq_divergence(wa, wb, first, args.context))
            sm = difflib.SequenceMatcher(None, [(k, v) for k, v, _ in wa],
                                         [(k, v) for k, v, _ in wb], autojunk=False)
            hunks = [op for op in sm.get_opcodes() if op[0] != "equal"]
            print(f"{len(hunks)} differing hunks; same (reg,value) write set: {same_multiset}"
                  + ("  (ordering only -- async init timing; not counted as failure)"
                     if same_multiset and not args.strict_order else ""))
            if not same_multiset:
                only_a = ma - mb
                only_b = mb - ma
                for label, extra in (("only in A", only_a), ("only in B", only_b)):
                    items = sorted(extra.items())
                    print(f"  {label}: {sum(extra.values())} writes")
                    for (key, val), cnt in items[: args.max]:
                        print(f"    {reg_name(*key)} = {fmt_val(val)} x{cnt}")

    # 2. per-register write values
    pa = per_reg(a_ev, WRITE_EVS)
    pb = per_reg(b_ev, WRITE_EVS)
    diffs = []
    for key in sorted(set(pa) | set(pb)):
        if key in exclude_w:
            continue
        if skipped(key, args):
            continue
        if pa.get(key) != pb.get(key):
            diffs.append(key)
    print(f"\n== per-register write values: {len(diffs)} registers differ")
    for key in diffs[: args.max]:
        print(f"  {reg_name(*key)}: A={summ(pa.get(key))} B={summ(pb.get(key))}")
    if diffs:
        rc = 1

    # 3. per-register read values
    ra = per_reg(a_ev, READ_EVS)
    rb = per_reg(b_ev, READ_EVS)
    diffs = []
    only = []
    for key in sorted(set(ra) | set(rb)):
        if key in nondet or skipped(key, args):
            continue
        if key not in ra or key not in rb:
            only.append(key)
        elif ra[key] != rb[key]:
            diffs.append(key)
    print(f"\n== per-register read values (excluding {len(nondet)} nondeterministic): "
          f"{len(diffs)} differ, {len(only)} read in only one trace")
    for key in diffs[: args.max]:
        print(f"  {reg_name(*key)}: A={summ(ra[key])} B={summ(rb[key])}")
    for key in only[: args.max]:
        side = "A" if key in ra else "B"
        print(f"  only {side}: {reg_name(*key)} {summ((ra if side == 'A' else rb)[key])}")
    if diffs or only:
        rc = 1

    # 4. irq / dma summary
    for name in ("irq", "dma_map", "dma_unmap", "dsb_exec", "reset"):
        ca = sum(1 for e in a_ev if e.get("ev") == name)
        cb = sum(1 for e in b_ev if e.get("ev") == name)
        print(f"{name}: A={ca} B={cb}")
    return rc


def summ(vals, n=6):
    if vals is None:
        return "<none>"
    shown = ",".join(fmt_val(v) for v in vals[:n])
    more = f",...(+{len(vals) - n})" if len(vals) > n else ""
    return f"[{shown}{more}]"


def cmd_nondet(args):
    evs = WRITE_EVS if args.writes else READ_EVS
    traces = [per_reg(load(p), evs) for p in args.traces]
    keys = set()
    for t in traces:
        keys |= set(t)
    nondet = []
    for key in sorted(keys):
        seqs = [t.get(key) for t in traces]
        if any(s != seqs[0] for s in seqs[1:]):
            nondet.append(key)
    kind = "write" if args.writes else "read"
    print(f"# Registers whose (consecutive-duplicate-collapsed) {kind}-value sequence")
    print("# differed between reference runs of the same backend.  Format:")
    print("# <vfio region index> <offset hex>   # name / per-run summaries")
    print(f"# derived from: {' '.join(args.traces)}")
    for key in nondet:
        seqs = [t.get(key) for t in traces]
        lens = "/".join(str(len(s)) if s is not None else "-" for s in seqs)
        print(f"{key[0]} 0x{key[1]:x}   # {reg_name(*key)} distinct-runs={lens}")
    return 0


def cmd_stats(args):
    events = load(args.trace)
    by_ev = collections.Counter(e.get("ev") for e in events)
    by_region = collections.Counter(
        (e.get("ev"), e.get("region")) for e in events if e.get("ev") in ACCESS_EVS
    )
    regs = collections.Counter(
        (e["region"], e["off"]) for e in events if e.get("ev") in ACCESS_EVS
    )
    print(f"{args.trace}: {len(events)} events, t_end={events[-1]['t'] if events else 0}s")
    for k, v in sorted(by_ev.items()):
        print(f"  {k}: {v}")
    for (ev, region), v in sorted(by_region.items()):
        print(f"  {ev} region {region}: {v}")
    print(f"  distinct registers: {len(regs)}")
    for key, v in regs.most_common(args.top):
        print(f"    {v:8d}  {reg_name(*key)}")
    return 0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="cmd", required=True)
    d = sub.add_parser("diff")
    d.add_argument("a", help="reference trace (e.g. reference/linux_i915.jsonl)")
    d.add_argument("b", help="candidate trace")
    d.add_argument("--nondet", default=None,
                   help="nondeterministic register list (default: reference/nondeterministic_regs.txt)")
    d.add_argument("--nondet-writes", default=None,
                   help="registers dropped from write comparison (default: reference/nondeterministic_writes.txt)")
    d.add_argument("--exclude-nondet-writes", action="store_true",
                   help="also drop the read-nondeterministic registers from write comparison")
    d.add_argument("--strict-order", action="store_true",
                   help="count a write-order difference as a failure even if the write multiset matches")
    d.add_argument("--ggtt-exact", action="store_true",
                   help="compare GGTT PTE writes including physical address bits")
    d.add_argument("--skip-ggtt", action="store_true", help="ignore GGTT PTE writes (bar0 >= 0x800000)")
    d.add_argument("--skip-region", type=int, action="append", default=[],
                   help="ignore a VFIO region entirely (e.g. 2 = GMADR aperture fb clears); repeatable")
    d.add_argument("--context", type=int, default=5)
    d.add_argument("--max", type=int, default=40, help="max registers listed per section")
    n = sub.add_parser("nondet")
    n.add_argument("traces", nargs="+")
    n.add_argument("--writes", action="store_true",
                   help="derive the write-side set (GGTT PTEs compared by flags only)")
    s = sub.add_parser("stats")
    s.add_argument("trace")
    s.add_argument("--top", type=int, default=20)
    args = parser.parse_args()
    if args.cmd == "diff":
        import os
        ref = os.path.join(os.path.dirname(os.path.abspath(__file__)), "reference")
        if args.nondet is None:
            args.nondet = os.path.join(ref, "nondeterministic_regs.txt")
        if args.nondet_writes is None:
            args.nondet_writes = os.path.join(ref, "nondeterministic_writes.txt")
        return cmd_diff(args)
    if args.cmd == "nondet":
        return cmd_nondet(args)
    return cmd_stats(args)


if __name__ == "__main__":
    sys.exit(main())
