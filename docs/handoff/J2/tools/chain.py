# chain.py TRACK AFTER1,AFTER2 OUTDIR [PATH...]: materialize baseline(shared tree)+dep chain files into OUTDIR
import sys, importlib.machinery, importlib.util, shutil, os
from pathlib import Path
p = "/home/dave/Dev/fsc/tools/wave/w"
ld = importlib.machinery.SourceFileLoader("wmod", p)
spec = importlib.util.spec_from_loader("wmod", ld); w = importlib.util.module_from_spec(spec); ld.exec_module(w)
track, after, out = sys.argv[1], sys.argv[2].split(","), Path(sys.argv[3])
want = sys.argv[4:]
S_id, S = w.snapshot()
chain = w.dep_chain(track, after)
print("chain:", [c["track"] + "/" + c["id"] for c in chain])
tmp = out.parent / (out.name + ".tmp"); tmp.mkdir(parents=True, exist_ok=True)
man, ok, rej = w.compose(S, chain, tmp)
shutil.rmtree(tmp, ignore_errors=True)
if rej: print("REJECTED:", [(x["track"], c) for x, c in rej])
n = 0
for rel, (s, exe) in man.items():
    if want and not any(rel == q or rel.startswith(q.rstrip("/") + "/") for q in want): continue
    d = out / rel; d.parent.mkdir(parents=True, exist_ok=True)
    if d.exists(): os.chmod(d, 0o644); d.unlink()
    shutil.copyfile(w.blob(s, exe), d); os.chmod(d, 0o755 if exe else 0o644); n += 1
(out / ".wave").mkdir(parents=True, exist_ok=True)
(out / ".wave/base").write_text(S_id + "\n")
print(n, "files; base", S_id)
