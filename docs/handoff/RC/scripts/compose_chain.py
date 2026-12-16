import sys, importlib.machinery, importlib.util, tempfile, pathlib, os
ld = importlib.machinery.SourceFileLoader("w", "/home/dave/Dev/fsc/tools/wave/w")
spec = importlib.util.spec_from_loader("w", ld); w = importlib.util.module_from_spec(spec); ld.exec_module(w)
track, after, out = sys.argv[1], sys.argv[2].split(","), pathlib.Path(sys.argv[3])
files = sys.argv[4:]
bid = w.current_baseline(); man = w.load_baseline(bid)
chain = w.dep_chain(track, after)
print("chain:", [m["track"]+"/"+m["id"] for m in chain])
with tempfile.TemporaryDirectory(dir=os.environ["TMPDIR"]) as td:
    man2, ok, rej = w.compose(man, chain, pathlib.Path(td))
print("rejected:", [(s["track"], [c[0] for c in conf]) for s, conf in rej])
for rel in files:
    e = man2.get(rel)
    d = out / rel; d.parent.mkdir(parents=True, exist_ok=True)
    if e: d.write_bytes(w.read_blob(e[0]))
    else: print("absent", rel)
