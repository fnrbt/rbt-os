# chaintree.py DEST TRACK[,TRACK..]: materialize shared tree + the tracks' pending
# sets with their --after chains (what `w selftest` composes), read-only use of w.
import sys, importlib.machinery, importlib.util, tempfile, shutil
from pathlib import Path
ld = importlib.machinery.SourceFileLoader("wmod", "/home/dave/Dev/fsc/tools/wave/w")
spec = importlib.util.spec_from_loader("wmod", ld); w = importlib.util.module_from_spec(spec); ld.exec_module(w)
dest = Path(sys.argv[1]); tracks = sys.argv[2].split(",")
S_id, S = w.snapshot()
chain = w.dep_chain("__trackV_probe__", tracks)
print("chain:", " ".join(m["track"] for m in chain))
tmpd = Path(tempfile.mkdtemp(dir=str(dest.parent)))
man, ok, rej = w.compose(S, chain, tmpd)
shutil.rmtree(tmpd, ignore_errors=True)
for x, c in rej: print("REJECTED", x["track"], [r for r, _, _ in c])
w.materialize(man, dest)
for n in (".git", ".cache"):
    q = dest / n
    if q.is_symlink(): q.unlink()
(dest / ".cache").mkdir(exist_ok=True)
print("tree", dest)
