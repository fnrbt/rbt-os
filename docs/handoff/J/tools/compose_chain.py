#!/usr/bin/env python3
# compose_chain.py DEST AFTER[,AFTER..] [PREFIX..]: baseline + pending dep chain -> DEST (files under PREFIXes only)
import sys, shutil, os, importlib.machinery, importlib.util
from pathlib import Path
spec = importlib.util.spec_from_loader("w", importlib.machinery.SourceFileLoader("w", "/home/dave/Dev/fsc/tools/wave/w"))
w = importlib.util.module_from_spec(spec); spec.loader.exec_module(w)
dest = Path(sys.argv[1]); after = sys.argv[2].split(","); prefs = sys.argv[3:] or ["os/"]
S_id, S = w.snapshot()
chain = w.dep_chain("C1probe", after)
print("chain:", " -> ".join(f"{m['track']}/{m['id']}" for m in chain))
tmp = dest.parent / (dest.name + ".tmp"); shutil.rmtree(tmp, ignore_errors=True); tmp.mkdir(parents=True)
man, ok, rej = w.compose(S, chain, tmp)
shutil.rmtree(tmp, ignore_errors=True)
for s, c in rej: print("REJECTED", s["track"], [r for r, _, _ in c])
n = 0
for rel, (sha, exe) in man.items():
    if any(rel.startswith(p) for p in prefs):
        p = dest / rel; p.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(w.blob(sha, exe), p); n += 1
        if exe: os.chmod(p, 0o755)
print("baseline", S_id, "files", n)
