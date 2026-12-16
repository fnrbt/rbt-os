import sys, importlib.machinery, importlib.util, tempfile, pathlib
ld = importlib.machinery.SourceFileLoader("wavew", "/home/dave/Dev/fsc/tools/wave/w")
spec = importlib.util.spec_from_loader("wavew", ld); w = importlib.util.module_from_spec(spec); ld.exec_module(w)
bid = w.current_baseline()
bid = bid if isinstance(bid, str) else bid[0]
man = w.load_baseline(bid)
subs = w.dep_chain("W.4", ["W.3"])
print("baseline", bid, "chain", [s["track"] for s in subs])
with tempfile.TemporaryDirectory(dir=sys.argv[1]) as td:
    m2, ok, rej = w.compose(man, subs, pathlib.Path(td))
print("rejected", [(s["track"], c) for s, c in rej])
out = pathlib.Path(sys.argv[1])
for rel in ["os/files.txt", "os/kernel.fs", "os/xhci.fs"]:
    e = m2.get(rel)
    (out / rel.replace("/", "_")).write_bytes(w.read_blob(e[0] if isinstance(e, (list, tuple)) else e))
