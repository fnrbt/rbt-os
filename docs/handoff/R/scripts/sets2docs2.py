import importlib.machinery, importlib.util, json, re, sys, glob, os
from pathlib import Path
l = importlib.machinery.SourceFileLoader("w", "/home/dave/Dev/fsc/tools/wave/w")
spec = importlib.util.spec_from_loader("w", l); w = importlib.util.module_from_spec(spec); l.exec_module(w)
ROOT, ST = w.ROOT, w.STATE
OUT = ROOT / "docs/handoff"
landed, outcome = set(), {}
for rp in sorted((ST / "waves").glob("*/report.txt"), key=lambda p: p.parent.name):
    for kind, t, i, rest in re.findall(r"^(LANDED|REJECTED|DEFERRED|REQUEUED|CONFLICT)\s+(\S+?)/(\S+)(.*)$", rp.read_text(errors="replace"), re.M):
        k = f"{t}/{i}"
        if kind == "LANDED": landed.add(k)
        outcome[k] = f"{kind} in wave {rp.parent.name}:{rest.strip()[:300]}"
withdrawn = w.withdrawn_ids()
pend = {m["track"]: m for m in w.pending()}
cands = {f"{t}/{m['id']}": m for t, m in pend.items()}
for k in outcome:
    if k in landed or k in withdrawn or k in cands: continue
    t, i = k.split("/", 1)
    p = ST / "subs" / t / i / "meta.json"
    if not p.exists(): continue
    later = [x for x in list(landed) + list(cands) if x.split("/")[0] == t and x.split("/", 1)[1] > i]
    if later: continue
    cands[k] = json.loads(p.read_text())
holds = {}
try:
    for l in (ST / "mq-hold.txt").read_text().splitlines():
        if "\t" in l:
            a, b_ = l.split("\t", 1); holds[a] = b_
except OSError:
    pass
def selftest_rec(m):
    k = m.get("selftest_key")
    st = m.get("selftested")
    if isinstance(st, dict):
        return f"PASS {st.get('when', '')} in {st.get('wave', '?')}" + (f" (note: {st['note']})" if st.get("note") else "")
    if st:
        return f"PASS (recorded at submit: {str(st)[:120]})"
    if k and (ST / "selftest-pass" / f"{k}.json").exists():
        try:
            j = json.loads((ST / "selftest-pass" / f"{k}.json").read_text())
            return f"PASS {j.get('when')} in {j.get('wave')} (base {j.get('base')})"
        except ValueError:
            return "PASS (record unreadable)"
    if m.get("untested"):
        return "UNTESTED (submitted with --untested)"
    return None
def selftest_of(t):
    ds = sorted(glob.glob(str(ST / "waves" / f"selftest-{t}-*")))
    for d in reversed(ds):
        pf = Path(d) / "progress.txt"
        if pf.exists():
            lines = [l.rstrip() for l in pf.read_text(errors="replace").splitlines() if l.strip()]
            return Path(d).name, lines[-4:]
    return None, []
skipped, rows = [], []
for k, m in sorted(cands.items()):
    t, sid = k.split("/", 1)
    d = OUT / t / "sets" / sid
    (d / "files").mkdir(parents=True, exist_ok=True)
    dels, big = [], []
    for rel, b, n, x in m["changes"]:
        if n is None:
            dels.append(rel); continue
        data = w.read_blob(n)
        if len(data) > 1 << 20 or (b"\0" in data[:8192] and not rel.endswith('.png')):
            big.append(f"{rel} ({len(data)} bytes{', binary' if b'\\0' in data[:8192] else ''})"); continue
        f = d / "files" / rel
        f.parent.mkdir(parents=True, exist_ok=True)
        f.write_bytes(data)
        if x: os.chmod(f, 0o755)
    diff = ST / "subs" / t / sid / "changes.diff"
    if diff.exists():
        txt = diff.read_bytes()
        (d / "changes.diff").write_bytes(txt if len(txt) <= 1 << 20 else txt[:1 << 20] + b"\n... [truncated at 1 MiB]\n")
    status = ("PENDING (queued)" if pend.get(t, {}).get("id") == sid else "NOT QUEUED")
    if k in outcome: status += f"; last wave result: {outcome[k]}"
    elif status.startswith("PENDING"): status += "; never gated"
    if t in holds:
        status += f"; HELD in the merge queue: {holds[t]}"
    stn, stl = selftest_of(t)
    strec = selftest_rec(m)
    tests = m.get("tests") or []
    tests = tests if isinstance(tests, list) else [tests]
    md = [f"# Wave set {k}", "", f"- status: {status}", f"- submitted: {m.get('submitted')}",
          f"- base baseline: {m.get('base')}", f"- --after: {' '.join(m.get('after') or []) or '(none)'}",
          f"- files: {len(m['changes'])} changed" + (f", deleted: {' '.join(dels)}" if dels else ""),
          "", "## Description", "", (m.get("desc") or "(none)").strip(), "", "## Claims (tests)", ""]
    md += [f"    {x}" for x in tests] or ["(none)"]
    if m.get("xfail"): md += ["", f"xfail: {m.get('xfail')} -- {m.get('xfail_reason')}"]
    md += ["", "## Selftest of this exact set", "", strec or "(no PASS record for this set's edits + claims + --after chain)"]
    md += ["", "## Latest selftest of this track (may be for an earlier version of the set)", ""]
    md += [f"{stn}:"] + [f"    {x[:250]}" for x in stl] if stn else ["(none found)"]
    md += ["", "## Layout", "", "- files/: the set's version of every changed file at its repo-relative path",
           "- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)"]
    if big: md += ["", "NOT CAPTURED (binary or > 1 MiB): " + "; ".join(big)]
    (d / "SET.md").write_text("\n".join(md) + "\n")
    rows.append((t, sid, status.split(";")[0], m.get("after") or []))
    if big: skipped.append((k, big))
json.dump(dict(rows=rows, skipped=skipped), open("/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackR/export/sets-1216.json", "w"), indent=1)
print(len(rows), "sets;", "skipped:", skipped)
