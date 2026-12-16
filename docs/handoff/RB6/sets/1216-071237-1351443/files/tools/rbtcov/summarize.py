#!/usr/bin/env python3
"""Summarize W7 coverage runs: python3 -I summarize.py OUTROOT (reads OUTROOT/*/coverage.tsv)."""
import csv, os, sys, collections

root = sys.argv[1]
rows = []
for sub in sorted(os.listdir(root)):
    p = os.path.join(root, sub, "coverage.tsv")
    if os.path.isfile(p):
        with open(p) as f:
            for r in csv.DictReader(f, delimiter="\t"):
                r["set"] = sub
                rows.append(r)

seen, uniq = set(), []
for r in rows:  # a file covered by several sets is counted once (first set wins)
    if r["file"] not in seen:
        seen.add(r["file"]); uniq.append(r)

status = collections.Counter(r["status"] for r in uniq)
print(f"W7 coverage: {len(uniq)} files  " + "  ".join(f"{k}={v}" for k, v in sorted(status.items())))
print()
print(f"{'file':34} {'set':8} {'status':17} {'fe':4} {'lower':13} {'aot':24} {'litB':>6} first gap / missing")
for r in uniq:
    note = r.get("category", "")
    if r["status"] == "FAIL":
        note = note + " :: " + r.get("first_error", "")[:140]
    print(f"{r['file']:34} {r['set']:8} {r['status']:17} {r['frontend']:4} {r['lower']:13} {r['aot']:24} {r.get('literal_bytes') or '':>6} {note[:200]}")

def split(s):
    return [x for x in (s or "").split(",") if x]

missing, provided = collections.Counter(), collections.Counter()
for r in uniq:
    for e in split(r.get("externals")):
        if e.startswith("+"):
            provided[e[1:]] += 1
        else:
            missing[e.lstrip("!")] += 1
print()
print("Unresolved externals: nothing rbtc links (F# runtime, crypto routines, kernel runtime) defines them (files):")
for k, v in missing.most_common():
    print(f"  {k:40} {v}")
print("  (none)" if not missing else "")
print(f"Externals the linked runtime modules provide: {len(provided)} symbols (" + ", ".join(k for k, _ in provided.most_common(12)) + ("..." if len(provided) > 12 else "") + ")")

mi_files, mi_uses, mi_where = collections.Counter(), collections.Counter(), collections.defaultdict(list)
for r in uniq:
    for kv in split(r.get("missing_intrinsics")):
        k, n = kv.rsplit(":", 1)
        mi_files[k] += 1; mi_uses[k] += int(n); mi_where[k].append(os.path.basename(r["file"]))
print()
print("Intrinsics no installed pack provides (direct uses per file; front end stops at the first one):")
for k, v in mi_uses.most_common():
    w = ",".join(mi_where[k][:8]) + (",..." if len(mi_where[k]) > 8 else "")
    print(f"  {k:28} uses={v:5} files={mi_files[k]:3}  {w}")

intr_files, intr_uses = collections.Counter(), collections.Counter()
structs = bits = noalloc = 0
for r in uniq:
    for kv in split(r.get("intrinsics")):
        if ":" in kv:
            k, n = kv.rsplit(":", 1)
            intr_files[k] += 1; intr_uses[k] += int(n)
    structs += int(r.get("struct_records") or 0)
    bits += int(r.get("bits_fields") or 0)
    noalloc += int(r.get("noalloc_fns") or 0)
print()
print(f"All CompilerIntrinsic uses (route: machine intrinsics RB2, ctx/closure/process RB3, struct/bits RB7):")
print(f"  [<Struct>] records: {structs}   [<Bits>] fields: {bits}   [<NoAlloc>] functions: {noalloc}")
print(f"  distinct CompilerIntrinsic names used: {len(intr_files)}")
for k, v in intr_uses.most_common():
    print(f"  {k:28} uses={v:5} files={intr_files[k]}")

tot = lambda k: sum(int(r.get(k) or 0) for r in uniq)
print()
print(f"Heap literal pool: largest per-file blob {max([int(r.get('literal_bytes') or 0) for r in uniq] + [0])} bytes")

gaps = collections.Counter()
for r in uniq:
    for g in (r.get("gaps") or "").split(" ;; "):
        if g.strip():
            gaps[g.strip()] += 1
if gaps:
    print()
    print("Front-end unsupported constructs:")
    for g, n in gaps.most_common():
        print(f"  {g}")

fe_rows = []
for sub in sorted(os.listdir(root)):
    p = os.path.join(root, sub, "fcs-errors.tsv")
    if os.path.isfile(p):
        with open(p) as f:
            fe_rows += list(csv.DictReader(f, delimiter="\t"))
if fe_rows:
    seen_e, by_file, by_code = set(), collections.Counter(), collections.Counter()
    rows_of = collections.defaultdict(list)
    for e in fe_rows:
        k = (e["file"], e["line"], e["col"], e["code"])
        if k in seen_e: continue
        seen_e.add(k); by_file[e["file"]] += 1; by_code[e["code"]] += 1
        rows_of[e["file"]].append(e)
    # one dump per file (OUTROOT/main/errors/<file>.tsv) so owners can be pointed at their own rows
    edir = os.path.join(root, "main", "errors")
    os.makedirs(edir, exist_ok=True)
    for fn, rs in rows_of.items():
        with open(os.path.join(edir, os.path.basename(fn) + ".tsv"), "w") as f:
            w = csv.DictWriter(f, fieldnames=list(rs[0].keys()), delimiter="\t", lineterminator="\n")
            w.writeheader()
            for r in sorted(rs, key=lambda r: (int(r["line"]), int(r["col"]))): w.writerow(r)
    print()
    print(f"FCS type errors: {len(seen_e)} in {len(by_file)} files; files clean: {len(uniq) - len(by_file)}/{len(uniq)}")
    print("  by code: " + ", ".join(f"{c}={n}" for c, n in by_code.most_common(12)))
    for fn, n in by_file.most_common():
        print(f"  {fn:34} {n}")
